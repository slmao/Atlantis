# Plan 0272: UI M10-R Batch B — Runtime Drop/Modal Safety, Templated Virtual Grid, CJK Glyph Parity, Scroll Zero-Alloc & Cold-Start Focus

- **Spec:** [Spec 0272](../specs/0272-ui-m10r-batch-b-runtime-templates-fonts-perf.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-22 (joint Spec 0272 + ADR 0309 + Plan 0272 sign-off)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement and verify [Spec 0272](../specs/0272-ui-m10r-batch-b-runtime-templates-fonts-perf.md) and [ADR 0309](../adr/0309-ui-templated-virtual-grid-breakpoint-state-and-input-provenance.md) (`M10-R3` + `M10-R4`: `P0-05`–`P0-07`, `P1-03`–`P1-05`, and managed `P1-06`) across `Atlantis.Ui.Core`, `Atlantis.Ui.Cli`, `Atlantis.Engine`, and `examples/csharp/RpgInventory/`.

## Milestones / Task Breakdown

1. **Core Hit/Drop Blocking, Breakpoint Continuity & Input Provenance (`P0-05`, `P0-07`, `P1-06`):**
   - Enforce `clipChildren` clipping in `UiLayoutEngine.cs` and opaque-panel drop/hit blocking (`IsOpaqueSurfaceBlocker`) in `UiInputRouter.cs` (preserving pass-through on transparent containers & `interactable: false` decorations).
   - Add `SnapshotActivePages`/`RestoreActivePages` on `UiControllerState.cs`, overlay/modal stack snapshot/restore in `UiInputRouter.cs` + `UiInstance.RebuildResolvedTree`, and live binding sync before `prevItems` fallback using `UiVirtualGrid.HasBoundItems`.
   - Add `UiInputSourceKind` (`NativeHost`, `SimulatedReplay`) on `UiInputSnapshot`, wire `UiInputAdapter.Capture` as `NativeHost`, and add cold-start focus acquisition in `UiInputRouter` / `UiInstance`.
2. **Component-Templated `UiVirtualGrid` & Zero-Alloc Scroll/Text (`P1-03`, `P1-05`):**
   - Validate component `itemTemplate` in `UiDocumentValidator.cs` (`MissingComponent`).
   - Expand and pool component `itemTemplate` cell subtrees (`frame`/`title`/`badge`/`overlayHost`) in `UiVirtualGrid.cs` via `UiComponentResolver`, updating parts/states/layout on rebind and cancelling descendant interactions on recycle.
   - Replace per-call `List` allocations in `UiTextLayout.cs` with cleared `[ThreadStatic]` scratch buffers and remove per-scroll string concatenation in `UiVirtualGrid.cs`.
3. **RPG Inventory Layout, GameLogic Hardening & Full CJK Font Re-Bake (`P0-05`, `P0-06`, `P1-03`, `P1-04`, `P1-06`):**
   - Update `examples/csharp/RpgInventory/assets/ui/inventory_screen.ui.json`: non-overlapping narrow breakpoint (`EquipmentPanel` + 3 slots + `ItemDetailPanel`), `clipChildren: true`, and `InventoryGrid` `itemTemplate: "ItemSlot@1.0.0"`.
   - Re-bake `examples/csharp/RpgInventory/assets/ui/fonts/noto_sans_sc_ui.afont.json` + `_page0.png` with `atlantis_font_baker` + SIL OFL 1.1 `NotoSansSC.ttf` covering all EN/zh-CN localized and dataset strings (`MissingGlyph == 0`); add `UiGlyphCoverageChecker` and wire into `UiProjectPackager.CheckProject`.
   - Harden `RpgInventoryState.cs` & `RpgInventoryModule.cs`: category-synced selection, hidden-item refusal, `ConfirmToken` + `ReplacedItemId` validation, `ReplaceItemKeyLive` slot cleanup, modal sync, and cold-start default focus; refresh `baselines/m9_inventory_baseline.json` if pool/component metrics change cleanly.
4. **Verification & Regression Gate:**
   - Add `tests/csharp/Atlantis.Ui.Tests/UiM10RBatchBTests.cs` (`P0-05`–`P0-07`, `P1-03`–`P1-06`) and extend `Atlantis.Engine.Tests` M9 Release steady-state + dynamic scroll/drag/anim/refresh allocation telemetry & source-vs-package negative counterexamples.
   - Run full C# rules, UI, Engine (Release `0 B` + live Vulkan `VVL=0`), Editor, and MCP UI regression suites; update `docs/specs/README.md` and open PR.

## Files / Modules Touched (expected)

- `src/csharp/Atlantis.Ui.Core/Text/UiTextLayout.cs`
- `src/csharp/Atlantis.Ui.Core/Text/UiGlyphCoverageChecker.cs` *(new)*
- `src/csharp/Atlantis.Ui.Core/Layout/UiLayoutEngine.cs`
- `src/csharp/Atlantis.Ui.Core/Layout/UiVirtualGrid.cs`
- `src/csharp/Atlantis.Ui.Core/Controllers/UiControllerState.cs`
- `src/csharp/Atlantis.Ui.Core/Components/UiComponentResolver.cs`
- `src/csharp/Atlantis.Ui.Core/Runtime/UiInputRouter.cs`
- `src/csharp/Atlantis.Ui.Core/Runtime/UiInstance.cs`
- `src/csharp/Atlantis.Ui.Core/Validation/UiDocumentValidator.cs`
- `src/csharp/Atlantis.Ui.Cli/UiProjectPackager.cs`
- `src/csharp/Atlantis.Engine/UiRuntimeHost.cs`
- `examples/csharp/RpgInventory/assets/ui/inventory_screen.ui.json`
- `examples/csharp/RpgInventory/assets/ui/fonts/noto_sans_sc_ui.afont.json`
- `examples/csharp/RpgInventory/assets/ui/fonts/noto_sans_sc_ui_page0.png`
- `examples/csharp/RpgInventory/src/GameLogic/RpgInventoryState.cs`
- `examples/csharp/RpgInventory/src/GameLogic/RpgInventoryModule.cs`
- `examples/csharp/RpgInventory/baselines/m9_inventory_baseline.json` *(if metrics update)*
- `tests/csharp/Atlantis.Ui.Tests/UiM10RBatchBTests.cs` *(new)*
- `tests/csharp/Atlantis.Ui.Tests/Program.cs`
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`
- `docs/specs/README.md`

## Sequencing & Dependencies

Step 1 (Core routing/breakpoint/input provenance) and Step 2 (templated `UiVirtualGrid` + zero-alloc text/scroll) land first so Step 3 (`RpgInventory` narrow layout, `ItemSlot@1.0.0` grid template, OFL `.afont` re-bake, and GameLogic guards) and Step 4 (end-to-end tests + Release allocation profiling + Vulkan verification) run against the final Core contracts.

## Verification Checklist

- [x] `P0-05`: `800×600` drag to `(600, 365)` triggers 0 equip mutations (source & package); valid drop to `equipAccessorySlot` succeeds once; opaque panel blocks behind drop while `DragPreview`/`overlayHost` pass through.
- [x] `P0-06`: Empty category disables action & blocks equip; hidden consumable cannot be consumed; slot change invalidates open `ConfirmDialog`; `ReplaceItemKeyLive` cleans stale equipped ID.
- [x] `P0-07`: `1280×720 ↔ 800×600` preserves open `ConfirmDialog` & controller page; same-frame empty collection + resize keeps `ItemCount == 0` and 0 `Enter` actions.
- [x] `P1-03`: `InventoryGrid` instantiates `ItemSlot@1.0.0` parts (`frame`/`title`/`badge`), missing template emits `MissingComponent`, `PoolCapacity < 40` at 1,000 items.
- [x] `P1-04`: Re-baked OFL `.afont` yields `MissingGlyph == 0` in EN & zh-CN across all 4 viewports; `check-project` flags missing glyphs.
- [x] `P1-05`: Release idle steady-state `0 B` (600 frames); alternating 1,000-frame scroll, drag, animation, and refresh allocations sampled and reported separately; 200-reload `X-2` `0` GPU leaks.
- [x] `P1-06` (managed): Cold-start default focus works without pre-injected focus; `UiInputAdapter` tags `NativeHost` vs. `SimulatedReplay`.
- [x] Regression gate: `check_csharp_rules`, `Atlantis.Ui.Tests`, `Atlantis.Engine.Tests` (incl. `ui-m7-runtime`, `ui-m9-rpg-inventory`, `live-ui-batches` `VVL = 0`), `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests --ui-mcp`.

## Rollback Plan

Revert the Batch B merge commit; all changes remain pure-managed + `RpgInventory` assets with zero C++/shader/C ABI schema migration.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Native C++ XInput/Win32 IME capture is explicitly tracked as a separate follow-up Spec.
