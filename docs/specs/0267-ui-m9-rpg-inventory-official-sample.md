# Spec 0267: UI-M9 Official RPG Inventory & Equipment Verification Project

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-21
- **Related Plan(s):** [Plan 0267](../plans/0267-ui-m9-rpg-inventory-official-sample.md)
- **Approval:** slmao, 2026-12-21 (joint Spec 0267 + ADR 0304 + Plan 0267 sign-off)
- **Related ADR(s):** [ADR 0304](../adr/0304-ui-m9-rpg-inventory-sample-architecture-and-m10-baseline.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Delivers **UI-M9** (Blueprint Ch. 22): an official, self-contained **RPG Inventory & Equipment** sample project (`examples/csharp/RpgInventory/`) exercising every M1–M8.6 capability together across one full authoring loop, two Human↔AI handoffs, a deterministic gameplay replay (Mouse+Keyboard, Touch, Gamepad), standalone UI packaging (`cooked/ui_package`, zero authoring/MCP assemblies), live Vulkan rendering (`VVL=0`), Release `0 B/frame` steady-state verification, and a versioned M10 comparison baseline (`baselines/m9_inventory_baseline.json`) — while keeping `RuinsAdventure` (`T02`) and `TimedRacing` (`T03`) untouched as compatibility regressions. Zero C++, shader, C ABI, NuGet, or MCP-tool-count changes.

## Motivation / Problem Statement

Unit and single-feature tests across M8.1–M8.6 validated individual widgets, responsive layouts, components, overlays, transitions, and complex input, but an RPG Inventory & Equipment screen stresses all of them simultaneously: virtualized 1,000-item grid recycling, reusable `ItemSlot@1.0.0` component instances with per-slot state gears, cross-panel drag-and-drop into occupied equipment slots, modal replacement confirmation with exact focus recovery, strict GameLogic ownership of item mutations, and protected Human↔AI co-editing across multiple revisions and selective undo.

## Goals

- Deliver `examples/csharp/RpgInventory/` with canonical `InventoryScreen` hierarchy (`CurrencyBar`, `CategoryTabs`, `InventoryGrid`, `EquipmentPanel`, `ItemDetailPanel`, `ItemTooltip`, `DragPreview`, `ConfirmDialog`), reusable `ItemSlot@1.0.0` component, `RpgDark` theme, SIL OFL 1.1 CJK font, and standalone `GameLogic`/`Launcher` projects.
- Enforce strict UI/GameLogic separation: widgets emit selection/drag/confirm intents only; `RpgInventoryState`/`RpgInventoryModule` validate equip, replace, consume, cancel, disabled, and disappeared-item rules and push authoritative snapshots back via `UiDataContext`.
- Provide deterministic seeded `Empty` (0), `Single` (1), and `Full1000` (1,000) datasets with fixed SHA-256 digests covering duplicate names with distinct business IDs, disabled items, ultra-long bilingual EN/zh-CN names, and removed items.
- Verify all five Blueprint Ch. 22 acceptance stages (**M9-1** Designer authoring, **M9-2** scoped/locked AI extension over MCP, **M9-3** Human handoff + narrow-screen AI pass + stale-revision zero-write + selective undo of only the second AI commit, **M9-4** full gameplay replay with anti-mis-equip guards & focus restoration, **M9-5** standalone UI packaging + replay + `A–C`/`X-1–X-4`/`T01–T10` + `RuinsAdventure`/`TimedRacing` regressions) and record `baselines/m9_inventory_baseline.json` for M10.

## Non-Goals

- Expanding native C++, shader, C ABI, NuGet, or MCP tool counts (closed 9-tool `ui.*` tier preserved).
- M10 bulk-editing / AI-context efficiency optimizations (those benchmark against M9's baseline in the next milestone).
- In-game UGC authoring or networked multiplayer inventory sync.

## Requirements

### Functional

- **R1 (Official Project Shell & `InventoryScreen` Hierarchy):**
  - Create `examples/csharp/RpgInventory/` matching `RuinsAdventure`'s project layout (`atlantis.project.json`, minimal scene/mesh catalog, `src/GameLogic`, `src/Launcher`, `assets/ui/`).
  - Author `assets/ui/components/ItemSlot.ui_component.json` (`ItemSlot@1.0.0` with `slotLabel`, `slotBadge`, `slotState` parameters, `slotState` controller covering `empty`/`selected`/`disabled`/`equipped`, `frame`/`title`/`badge` parts, `extra` slot), `themes/RpgDark.ui_theme.json`, SIL OFL 1.1 `noto_sans_sc_ui` font, `ui_catalog.json` (EN + zh-CN), and `inventory_screen.ui.json` containing `CurrencyBar`, `CategoryTabs`, `InventoryGrid` (`Grid`, `selectionMode: "multiple"`, `draggable: true`, `dragPayloadType: "item"`, `touchScrollArbitration: "auto"`, `autoColumns: true`), `EquipmentPanel` (`equipWeaponSlot`, `equipArmorSlot`, `equipAccessorySlot` `ItemSlot@1.0.0` instances with `dropAcceptTypes`), `ItemDetailPanel`, `ItemTooltip` (`Tooltip`), `DragPreview`, and `ConfirmDialog` (`Modal`) plus transitions and narrow-screen breakpoint.
- **R2 (Deterministic 0 / 1 / 1,000 Datasets & Authoritative `GameLogic`):**
  - Implement `RpgInventoryDataset` generating deterministic seeded (`20261221`) `Empty` (0), `Single` (1), and `Full1000` (1,000) snapshots with SHA-256 content digests, including duplicate-name distinct-ID items, disabled items, ultra-long bilingual EN/zh-CN names, and removable items.
  - Implement `RpgInventoryState` & `RpgInventoryModule : IGameModule` owning currencies, equipment slots, category filter, selected detail projection, tooltip state, and pending replacement confirmation. Dragging an item onto an occupied equipment slot opens `ConfirmDialog`; confirming mutates state **exactly once**; cancelling, disabled/incompatible items, mid-drag removal, or business-key swap mutate **zero** items; closing `ConfirmDialog` restores focus to the valid business-key target.
- **R3 (M9-1 Designer Authoring & M9-2 / M9-3 Human↔AI Handoff Verification):**
  - **M9-1:** Open `inventory_screen.ui.json` in `UiEditorWorkspaceModel`, verify component version/digest/overrides, switch live between `Empty` → `Single` → `Full1000` without editing JSON, verify category filtering + scrolling preserves exact business item ID in `ItemDetailPanel`, and verify `T01` byte-identical save/reopen.
  - **M9-2:** Over real stdio MCP (`9` tools unchanged), lock `CurrencyBar` (`Subtree`) and `EquipmentPanel` (`Subtree`), authorize AI strictly to `ItemDetailPanel`, have AI add rarity/comparison/long-text layout (`ui.preview_diff` + `ui.commit`), and verify protected regions have zero visual/hit/action changes and retain commit receipts.
  - **M9-3:** Human tweaks AI's detail layout, authorizes a second AI pass for narrow-screen adaptation, replays an expired `expectedRevision` request (**0 writes**, `StaleRevision`), selectively undoes **only** the second AI commit (`targetRevision`), verifies first AI work + human tweaks survive intact, saves/reopens, and confirms component & instance remain editable.
- **R4 (M9-4 Gameplay Replay & M9-5 Standalone Package + Regressions + M10 Baseline):**
  - **M9-4:** Replay category switch → scroll 1,000 → select → tooltip → drag-equip to occupied slot → confirm replace → cancel / invalid / mid-drag removal / key-swap across MouseKeyboard, Touch, and Gamepad, verifying exact authoritative state, single equip action, zero mis-equips, and exact focus recovery.
  - **M9-5:** Package `assets/ui` via `UiProjectPackager.BuildPackage`, verify `ui_package_manifest.json` & zero authoring/MCP assemblies (`T09`/`T10`), run `RpgInventoryModule` against packaged `cooked/ui_package` replaying the identical M9-4 sequence, verify identical gameplay state & `O(visible)` pool count, Release `0 B/frame` steady-state, live Vulkan `live-ui-batches` (`VVL=0`), 200-reload zero-leak (`X-2`), and full `RuinsAdventure` (`T02`) / `TimedRacing` (`T03`) / `A–C` / `T01–T10` regressions.
  - Commit versioned `examples/csharp/RpgInventory/baselines/m9_inventory_baseline.json` capturing dataset digests, component digest, pool/visible metrics, `0 B/frame` steady state, and M9-1..M9-5 verification metrics as the M10 baseline.

### Non-functional

- **Performance:** Steady-state `RpgInventoryModule` `OnFixedTick`/`OnUpdate` + `UiInstance.ProcessInput` + `BuildBatches` with 1,000 items allocates `0 B/frame` in Release; visible grid pool stays `O(visible)` (`< 40` cells for 1,000 items); 200 UI reloads leak `0` textures.
- **Compatibility:** `RuinsAdventure`, `TimedRacing`, and all M1–M8.6 suites remain 100% green and untouched.
- **Portability:** Pure managed C#/.NET 10, zero new NuGet packages, zero C++/shader/C ABI changes.

## Proposed Design

1. **Official Sample Assets & UI (`examples/csharp/RpgInventory/`):** Author project manifest, minimal stage scene/mesh, `ItemSlot@1.0.0`, `RpgDark` theme, SIL OFL 1.1 CJK font, `ui_catalog.json`, `inventory_screen.ui.json`, and `baselines/m9_inventory_baseline.json`.
2. **Official GameLogic & Standalone Launcher (`examples/csharp/RpgInventory/src/`):** Implement `RpgInventoryDataset.cs`, `RpgInventoryState.cs`, `RpgInventoryModule.cs`, and `Launcher/Program.cs`.
3. **End-to-End Acceptance Suites (`tests/`, `src/editor_app/tests/`, `src/mcp/tests/`):** Add `UiM9RpgInventoryTests.cs` (`M9-1`/`M9-4`/`M9-5`), extend `UiEditorTests.cs` (`M9-1` Editor + `T01`), extend `UiMcpTests.cs` (`M9-2` + `M9-3` full handoff & selective undo), and extend `Atlantis.Engine.Tests` (`M9-4`/`M9-5` packaged replay, Release `0 B/frame`, live Vulkan `VVL=0`, 200-reload `X-2`).

## Architectural Impact

Yes (repository structure & official sample contract) — adds the official `examples/csharp/RpgInventory/` sample project establishing the authoritative GameLogic-owned inventory mutation contract, deterministic 0/1/1,000 dataset digests, and versioned M10 comparison baseline. Recorded in [ADR 0304](../adr/0304-ui-m9-rpg-inventory-sample-architecture-and-m10-baseline.md). Zero C++, shader, C ABI, NuGet, or MCP-tool-count changes.

## Alternatives Considered

- **Embed RPG Inventory only inside `tests/csharp/Atlantis.Ui.Tests/Fixtures/`:** Rejected — Blueprint Ch. 22 requires an official standalone game project with real `GameLogic`/`Launcher`, packageable UI assets, and a versioned baseline reused directly by M10.
- **Let UI widgets mutate inventory quantities directly on drop:** Rejected — violates Blueprint Ch. 22 separation; widgets must emit intents while `GameLogic` validates rules and returns authoritative state.

## Testing & Verification Plan

- **Unit & Package Tests (`Atlantis.Ui.Tests`):** `UiM9RpgInventoryTests.cs` (`M9-1`, `M9-4`, `M9-5` source + packaged replay & manifest checks).
- **Editor & MCP Tests (`Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`):** `M9-1` Editor authoring/snapshot switching/`T01`; `M9-2` + `M9-3` locked/scoped AI authoring, human handoff, stale-revision zero-write, selective undo of 2nd AI commit, save/reopen editability.
- **Engine / Vulkan / Release `0 B/frame` (`Atlantis.Engine.Tests`):** `RpgInventoryModule` source vs packaged `cooked/ui_package` replay parity, Release `0 B/frame` over 600 frames with 1,000 items, 200-reload zero texture leak, live Vulkan `live-ui-batches` (`VVL=0`), `RuinsAdventure` (`T02`) + `TimedRacing` (`T03`), Avalonia `--ui-smoke` (`exit=0`), and `--gate --applies`.

## Risks & Open Questions

- **Android physical-device verification:** Host Windows verification runs deterministic touch, gamepad, and mouse+keyboard replays plus live Vulkan rendering; real Android device touch/resume capture remains hardware-gated outside host CI.

## Out of Scope / Future Work

M10 authoring & AI-efficiency optimizations (M10.1–M10.4) benchmarked directly against `examples/csharp/RpgInventory/baselines/m9_inventory_baseline.json`.
