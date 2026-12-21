# Spec 0272: UI M10-R Batch B — Runtime Drop/Modal Safety, Templated Virtual Grid, CJK Glyph Parity, Scroll Zero-Alloc & Cold-Start Focus

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-22
- **Related Plan(s):** [Plan 0272](../plans/0272-ui-m10r-batch-b-runtime-templates-fonts-perf.md)
- **Approval:** slmao, 2026-12-22 (joint Spec 0272 + ADR 0309 + Plan 0272 sign-off)
- **Related ADR(s):** [ADR 0309](../adr/0309-ui-templated-virtual-grid-breakpoint-state-and-input-provenance.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Closes **M10-R3** and **M10-R4** (`P0-05`–`P0-07`, `P1-03`–`P1-05`, and the pure-managed slice of `P1-06`) from the `ae29bfe` M10-R review: eliminates narrow-screen equipment/detail overlap and adds opaque-surface & clip-bounded drop-target routing (`P0-05`); hardens RPG `GameLogic` category filtering, hidden-item refusal, stale-confirmation invalidation, and key-swap equipment cleanup (`P0-06`); preserves controller pages, overlay/modal stack, and bound-empty-vs-unbound virtual collection state across breakpoint rebuilds (`P0-07`); instantiates registered component `itemTemplate` (`ItemSlot@1.0.0`) inside `UiVirtualGrid` (`P1-03`); re-bakes `RpgInventory` SIL OFL 1.1 NotoSansSC `.afont` for `MissingGlyph = 0` and adds build-time glyph coverage diagnostics in `UiProjectPackager` (`P1-04`); removes per-scroll `UiTextLayout`/`UiVirtualGrid` heap allocations and separates idle vs. dynamic performance sampling (`P1-05`); and implements cold-start default focus plus explicit `UiInputSourceKind` (`NativeHost` vs. `SimulatedReplay`) tagging (`P1-06` managed slice, deferring C++ Platform/C ABI v1.13 native XInput & Win32 IME to a separate Spec).

## Motivation / Problem Statement

The `ae29bfe` M10-R audit surfaced three P0 runtime/gameplay defects and four P1 quality gaps:
1. **`P0-05`:** At `800×600`, `EquipmentPanel`'s `equipSlotList` overflows below `y=336` behind `ItemDetailPanel` (`y=344`), and `HitTestDropTarget` skips opaque sibling `Panel`s, causing a drag onto `detailTitle` `(600, 365)` to trigger `equipment.dropAccessory`.
2. **`P0-06`:** Switching categories leaves hidden items selected (allowing equip on empty categories and consuming hidden potions); `ConfirmPendingReplace` ignores concurrent slot changes (`ReplacedItemId`); `ReplaceItemKeyLive` leaves stale equipped IDs.
3. **`P0-07`:** `UiInstance.RebuildResolvedTree` drops open overlays/modal stack and resets controller pages to defaults on breakpoint crossing, and restores 1,000 old items when a collection is emptied on the same frame as a resize.
4. **`P1-03`:** `UiVirtualGrid` ignores component `itemTemplate` (`ItemSlot@1.0.0`) and spawns a bare `Button` with no child parts.
5. **`P1-04`:** `RpgInventory`'s `.afont` only holds 195 glyphs from older samples, missing Chinese characters in headings and bilingual item names (`MissingGlyph > 0`), with no build-time glyph check.
6. **`P1-05`:** `UiTextLayout.Layout` allocates two fresh `List<T>` per call and `UiVirtualGrid` interpolates display strings on every cell rebind (~24–58 KB/frame during scroll); steady-state checks also need raw multi-run reporting and separate dynamic budgets.
7. **`P1-06` (managed slice):** Cold-start keyboard/gamepad focus relies on test-injected focus, and `UiInputSnapshot` does not distinguish `NativeHost` captures from `SimulatedReplay` injections.

## Goals

- Guarantee zero false drops/clicks through opaque panels or clipped regions across all 4 viewports (`P0-05`).
- Enforce authoritative category-scoped selection, confirmation token/slot verification, and key-swap consistency in `RpgInventoryState` (`P0-06`).
- Preserve modal blocking, overlay stack, controller pages, and bound-empty collections across breakpoint transitions (`P0-07`).
- Share `ItemSlot@1.0.0` cleanly across `InventoryGrid` virtual cells and `EquipmentPanel` (`P1-03`).
- Achieve `MissingGlyph == 0` in EN and zh-CN across `RpgInventory`, `RuinsAdventure`, and `TimedRacing`, enforced by `Atlantis.Ui.Cli check-project` / `build-package` (`P1-04`).
- Eliminate per-scroll scratch list and string-format allocations in `UiTextLayout` / `UiVirtualGrid` and report idle, scroll, drag, animation, and refresh allocation profiles separately (`P1-05`).
- Establish cold-start default focus and explicit `UiInputSourceKind` provenance in managed runtime & `Atlantis.Engine` (`P1-06` managed slice).

## Non-Goals

- Native C++ `Platform` / `atlantis_runtime_capi` v1.13 XInput gamepad and Win32 `WM_IME_*` host forwarding (explicitly split into a dedicated follow-up Spec).
- Batch C items (`M10-R5` Editor window multi-select UI / `ui.describe` part context / MCP Review staging; `M10-R6` benchmark rigor / cross-frame Vulkan screenshots / 3 standalone packages).
- Any NuGet additions, C++/shader/C ABI changes, or MCP tool-count changes.

## Requirements

### Functional

- **R1 (`P0-05` Narrow-Screen Bounds & Opaque-Surface Drop/Hit Routing):**
  - Rearrange `examples/csharp/RpgInventory/assets/ui/inventory_screen.ui.json` narrow breakpoint (`maxWidth: 900`) so `EquipmentPanel`, `equipSlotList` (3 slots), and `ItemDetailPanel` (heading, title, stats, description, button) fit strictly inside non-overlapping parent bounds (`EquipmentPanel` ends above `ItemDetailPanel`) with `clipChildren: true` on `EquipmentPanel` and `ItemDetailPanel`.
  - In `UiInputRouter.HitTestDropTarget` and `HitTestInteractive`, stop traversal on opaque non-pass-through `Panel` surfaces (`backgroundColor.A >= 0.05` and `interactable` not explicitly `false`) while preserving pass-through on transparent containers (`alpha == 0`, e.g., `overlayHost`) and explicit `interactable: false` decorations (e.g., `DragPreview`, `Tooltip`).
  - Enforce `clipChildren` clipping in `UiLayoutEngine` so clipped child regions never render or accept hits/drops.
- **R2 (`P0-06` Authoritative RPG Filter, Confirm & Key-Swap Rules):**
  - `RpgInventoryState.SetCategory` reconciles `SelectedItemId` strictly against `_filteredView` (empty category clears selection and disables `detailActionBtn`).
  - `ActivateSelectedItem` refuses disabled, missing, or filtered-out hidden items (0 equip/consume mutations); consuming the last stack item reconciles selection against `_filteredView`.
  - `RpgPendingEquip` carries a monotonic `ConfirmToken` (`_equipStateVersion`); `ConfirmPendingReplace` re-verifies item validity, slot match, `_equippedIds[slot] == ReplacedItemId`, and token match, aborting with 0 mutations on any concurrent change.
  - `ReplaceItemKeyLive` cleans up any equipped slot referencing `oldItemId` and invalidates affected `PendingReplace`; `RpgInventoryModule` closes `ConfirmDialog` whenever `PendingReplace` becomes null.
- **R3 (`P0-07` Breakpoint Rebuild Continuity & Bound-Empty Distinction):**
  - `UiControllerState` adds `SnapshotActivePages()` / `RestoreActivePages(...)` invoked across `UiInstance.RebuildResolvedTree` so active controller pages survive breakpoint rebuilds.
  - `UiInstance.RebuildResolvedTree` snapshots and restores open overlay state and `_inputRouter` overlay/modal stack entries (emitting cancel once and purging captures if an overlay node no longer exists).
  - `UiVirtualGrid` tracks `HasBoundItems`; `RebuildResolvedTree` syncs live `_data` bindings before restoring imperative `prevItems`, so emptying bound data on the same frame as a breakpoint resize keeps `ItemCount == 0`, clears focus, and triggers 0 actions on `Enter`.
- **R4 (`P1-03` Component-Templated `UiVirtualGrid`):**
  - `UiDocumentValidator` emits `UiErrorCode.MissingComponent` when a `List`/`Grid` `itemTemplate` referencing `@` cannot be resolved in `UiProjectCatalog.Components`.
  - `UiVirtualGrid` resolves component `itemTemplate` (e.g., `ItemSlot@1.0.0`), expands pooled cell subtrees (`frame`, `title`, `badge`, `overlayHost`) through `UiComponentResolver`, updates part text/badge/disabled/selected/equipped visuals on rebind, lays out cell children inside `cell.CanvasRect`, and purges stale interactions/focus/state on recycle.
  - `examples/csharp/RpgInventory/assets/ui/inventory_screen.ui.json` sets `"itemTemplate": "ItemSlot@1.0.0"` on `InventoryGrid` (sharing the same template as `EquipmentPanel`), keeping `PoolCapacity < 40` at `1280×720` with 1,000 items.
- **R5 (`P1-04` Bilingual CJK Glyph Re-Bake & Build-Time Coverage Check):**
  - Re-bake `examples/csharp/RpgInventory/assets/ui/fonts/noto_sans_sc_ui.afont.json` + atlas PNG using `atlantis_font_baker` and SIL OFL 1.1 `NotoSansSC.ttf` covering printable ASCII plus every localized & dataset Chinese character in `RpgInventory` (`MissingGlyph == 0` in EN & zh-CN across all 4 viewports).
  - Add `UiGlyphCoverageChecker` (called by `UiProjectPackager.CheckProject`) checking static screen texts, `ui_catalog.json` localization tables, and sample port values against baked fonts, emitting per-widget/key missing codepoints (`UiErrorCode.MissingGlyph`).
- **R6 (`P1-05` Scroll Zero-Alloc Optimization & Separated Dynamic Profiling):**
  - Replace per-call `List` allocations in `UiTextLayout.Layout` with reusable `[ThreadStatic]` scratch buffers (cleared before/after use, zero cross-call retention).
  - Eliminate per-scroll string interpolation in `UiVirtualGrid` (templated cells bind `item.Label` and `item.Badge` directly; non-templated cells pre-format/cache labels on `SetItems` rather than during scroll rebind).
  - Extend `Atlantis.Engine.Tests` M9 performance suite to report raw runs separately for **Idle Steady-State (`0 B` over 600 frames)**, **Alternating Scroll (`±3`, 1,000 frames after 200 warmup)**, **Drag**, **Animation**, and **Data Refresh**, verifying steady-state `0 B` and bounded near-zero/zero scroll allocation with explicit budgets.
- **R7 (`P1-06` Managed Cold-Start Focus & Input Source Provenance):**
  - Add `public enum UiInputSourceKind : byte { NativeHost = 0, SimulatedReplay = 1 }` and additive `UiInputSourceKind SourceKind = UiInputSourceKind.SimulatedReplay` on `UiInputSnapshot`; `UiInputAdapter.Capture` tags `NativeHost`; `UiInputRouter`/`UiInstance` exposes `LastInputSourceKind`.
  - Automatically acquire initial valid focus in `UiInstance` when keyboard/gamepad navigation arrives with no focused node, and initialize default focus cleanly in `RpgInventoryModule.MountInventoryScreen` so cold-start navigation/equip/cancel works without pre-injected focus.

### Non-functional

- **Performance:** Steady-state `0 B/frame` over 600 frames on 1,000-item templated `RpgInventory` (`PoolCapacity < 40`); alternating 1,000-frame scroll allocation reduced from ~24–58 KB/frame to `< 1 KB/frame` (target `0 B/frame`).
- **Memory:** 200-reload GPU texture check (`X-2`) leaks 0 textures; `[ThreadStatic]` text-layout scratch buffers hold bounded capacity with no retained font/string references after layout returns.
- **Portability:** Pure managed `.NET 10`, zero new NuGet packages, zero C++/shader/C ABI changes.
- **Safety / Compatibility:** `RuinsAdventure` (`T02`), `TimedRacing` (`T03`), M1–M10 and Batch A suites remain 100% green.

## Proposed Design

1. **`Atlantis.Ui.Core`:**
   - `Text/UiTextLayout.cs`: `[ThreadStatic]` reusable scratch buffers (`s_runes`, `s_lineRanges`, `s_missing`) cleared on exit; `Text/UiGlyphCoverageChecker.cs` *(new)* for codepoint coverage checks.
   - `Layout/UiLayoutEngine.cs`: enforce `clipChildren` clipping on `Panel`/`Stack` when set; expose allocation-free `LayoutSubtree` helper for templated virtual cells.
   - `Layout/UiVirtualGrid.cs`: resolve component `itemTemplate` via `UiComponentResolver`, expand & pool component cell subtrees (`frame`/`title`/`badge`), bind item label/badge/state gears without per-scroll string allocation, add `HasBoundItems`, and cancel descendant interactions on recycle.
   - `Controllers/UiControllerState.cs` & `Runtime/UiInstance.cs` & `Runtime/UiInputRouter.cs`: add controller page snapshot/restore, overlay/modal stack snapshot/restore across `RebuildResolvedTree`, live binding sync before `prevItems` fallback, opaque-panel drop/hit blocking (`IsOpaqueSurfaceBlocker`), `UiInputSourceKind` provenance, and cold-start focus acquisition.
   - `Validation/UiDocumentValidator.cs`: validate component `itemTemplate` specifiers against `UiProjectCatalog.Components`.
2. **`Atlantis.Ui.Cli` & `Atlantis.Engine`:**
   - `Atlantis.Ui.Cli/UiProjectPackager.cs`: invoke `UiGlyphCoverageChecker` during `CheckProject`.
   - `Atlantis.Engine/UiRuntimeHost.cs`: pass `SourceKind: UiInputSourceKind.NativeHost` in `UiInputAdapter.Capture`.
3. **`examples/csharp/RpgInventory/`:**
   - `assets/ui/inventory_screen.ui.json`: fix narrow breakpoint (`maxWidth: 900`) bounds & `clipChildren: true`; wire `InventoryGrid` `itemTemplate: "ItemSlot@1.0.0"`.
   - `assets/ui/fonts/noto_sans_sc_ui.afont.json` + `_page0.png`: re-baked with `atlantis_font_baker` + SIL OFL 1.1 `NotoSansSC.ttf` for 0 missing EN/zh-CN glyphs.
   - `src/GameLogic/RpgInventoryState.cs` & `RpgInventoryModule.cs`: category-synced selection, hidden-item refusal, `ConfirmToken` + `ReplacedItemId` verification, key-swap slot cleanup, modal sync, and cold-start default focus.

## Architectural Impact

**Yes** — extends `Atlantis.Ui.Core` public runtime/layout contracts (`UiVirtualGrid` component template instantiation & `HasBoundItems`, `UiInputSourceKind` on `UiInputSnapshot`, `UiControllerState` snapshot/restore, `UiInputRouter` opaque-surface hit blocking, and `UiGlyphCoverageChecker`) and `UiProjectPackager` glyph checks. Recorded in [ADR 0309](../adr/0309-ui-templated-virtual-grid-breakpoint-state-and-input-provenance.md). Zero C++, shader, C ABI, NuGet, or MCP tool-count changes.

## Alternatives Considered

- **Disable drop pass-through only in `inventory_screen.ui.json` without fixing `HitTestDropTarget`:** Rejected; leaves any future overlapping opaque panel vulnerable to behind-panel drops. Both layout and engine hit-testing must be fixed.
- **Bundle native Windows XInput & Win32 IME C++ changes into Batch B:** Rejected per user direction; C++ `Platform` + C ABI v1.13 changes deserve a dedicated Spec/ADR so Batch B stays pure-managed and independently verifiable.

## Testing & Verification Plan

- **`Atlantis.Ui.Tests` (`UiM10RBatchBTests.cs`):**
  - `P0-05`: `800×600` drag from `(260,380)` to `detailTitle` `(600,365)` -> 0 drops/equip mutations across source & packaged UI; valid drop onto `equipAccessorySlot` succeeds once; opaque panel blocks behind drop while `DragPreview`/`overlayHost` pass through.
  - `P0-06`: Single-weapon -> Armor empty-category equip refused & detail cleared; potion selected -> Weapon switch refuses consume; slot changed while `ConfirmDialog` open invalidates old confirmation (0 mutations); `ReplaceItemKeyLive` cleans stale equipped ID.
  - `P0-07`: `1280×720 ↔ 800×600` with open `ConfirmDialog` & `category="weapon"` preserves modal blocking & controller page; same-frame empty collection + resize keeps `ItemCount == 0` with no focus and 0 `Enter` actions.
  - `P1-03`: `InventoryGrid` instantiates `ItemSlot@1.0.0` parts (`frame`/`title`/`badge`), unresolvable `itemTemplate` emits `MissingComponent`, 0/1/1,000 scroll & key-swap recycle cleanly (`PoolCapacity < 40`).
  - `P1-04`: `RpgInventory` EN + zh-CN across all 4 viewports has `MissingGlyph == 0`; `UiProjectPackager.CheckProject` flags injected missing codepoints.
  - `P1-06`: Cold-start default focus navigates & equips without pre-injected focus; `UiInputAdapter.Capture` tags `NativeHost` vs. `SimulatedReplay`.
- **`Atlantis.Engine.Tests` (`ui-m9-rpg-inventory`, Release):**
  - Source vs. `cooked/ui_package` replay parity (including the 3 M9 negative counterexamples).
  - Raw separated allocation checks: Idle steady-state (`0 B` / 600 frames), alternating scroll (`±3`, 1,000 frames after 200 warmup), drag, animation, data refresh, plus 200-reload `X-2` (`0` GPU leaks).
- **Regression Gate:** `check_csharp_rules.cmake`, `Atlantis.Ui.Tests` (all suites), `Atlantis.Engine.Tests` (`ui-m7-runtime`, `ui-m9-rpg-inventory`, `ruins-adventure`, `timed-racing`), `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests --ui-mcp`, and live Vulkan `live-ui-batches` (`VVL = 0`).

## Risks & Open Questions

- **Risk:** Switching `InventoryGrid` to `itemTemplate: "ItemSlot@1.0.0"` changes cell child hierarchy (`cell_i/frame`, `cell_i/title`, `cell_i/badge`) vs. flat `Button` cells. **Mitigation:** Ensure `UiVirtualGrid` keeps `cell_i` (or its interactive `frame`) bound to `BoundVirtualIndex` & `RuntimeItemKey`, preserving existing hit-test, drag-start, selection, focus, and `GetVirtualCollection("InventoryGrid")` APIs across all M8–M10 tests.

## Out of Scope / Future Work

- Native Windows XInput gamepad & Win32 `WM_IME_COMPOSITION` forwarding via C++ `Platform` + C ABI v1.13 (separate follow-up Spec).
- Batch C (`M10-R5` + `M10-R6`: Editor window multi-select UI, `ui.describe` component part context, MCP preview-to-Review staging, baseline-checked benchmark, cross-frame Vulkan screenshots & 3 standalone packages).
