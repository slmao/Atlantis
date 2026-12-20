# Plan 0267: UI-M9 Official RPG Inventory & Equipment Verification Project

- **Spec:** [Spec 0267](../specs/0267-ui-m9-rpg-inventory-official-sample.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-21 (approved Spec 0267, ADR 0304, and Plan 0267 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Build the official `examples/csharp/RpgInventory/` sample project (UI assets, reusable `ItemSlot@1.0.0` component, `RpgDark` theme, deterministic 0/1/1,000 datasets, authoritative `GameLogic`, standalone `Launcher`, and `baselines/m9_inventory_baseline.json`) and verify all five Blueprint Ch. 22 stages (`M9-1`..`M9-5`) across Editor, MCP, standalone UI packaging, Release `0 B/frame`, live Vulkan (`VVL=0`), and existing sample regressions (`RuinsAdventure`, `TimedRacing`) with zero C++/shader/C ABI/NuGet changes.

## Milestones / Task Breakdown

1. **Official Project Shell & `InventoryScreen` UI Assets (`examples/csharp/RpgInventory/`):**
   - Create `atlantis.project.json`, `assets/asset_catalog.txt`, minimal `assets/meshes/pedestal.mesh.txt`, and `assets/scenes/inventory_stage.scene.txt` (R1).
   - Copy verified SIL OFL 1.1 CJK font (`noto_sans_sc_ui.afont.json`, `noto_sans_sc_ui_page0.png`, `OFL-1.1.txt`), author `assets/ui/components/ItemSlot.ui_component.json` (`ItemSlot@1.0.0`), `themes/RpgDark.ui_theme.json`, `ui_catalog.json` (EN + zh-CN), and `inventory_screen.ui.json` with full `CurrencyBar` / `CategoryTabs` / `InventoryGrid` / `EquipmentPanel` / `ItemDetailPanel` / `ItemTooltip` / `DragPreview` / `ConfirmDialog` hierarchy, controllers, transitions, breakpoints, and explicit `nav*` links (R1).
2. **Deterministic Datasets, Authoritative `GameLogic` & Standalone `Launcher`:**
   - Implement `RpgInventoryDataset.cs` (`Empty` 0 / `Single` 1 / `Full1000` 1,000 seeded snapshots + SHA-256 digests), `RpgInventoryState.cs` (authoritative inventory, equipment slots, category filter, equip/replace/consume/cancel/disappearance validation), and `RpgInventoryModule.cs` (`IGameModule` supporting source `assets/ui` and packaged `cooked/ui_package`, `0 B/frame` steady-state updates) (R2).
   - Add `src/GameLogic/GameLogic.csproj`, `src/Launcher/Launcher.csproj`, `src/Launcher/Program.cs`, and `baselines/m9_inventory_baseline.json` (R2, R4).
3. **M9-1..M9-5 End-to-End Acceptance Tests & Regression Gate:**
   - Add `tests/csharp/Atlantis.Ui.Tests/UiM9RpgInventoryTests.cs` + wire into `Program.cs` (`ui-m7-stability` & `ui-m9-rpg-inventory`) covering `M9-1` (0/1/1,000 snapshots + digest + component/overrides), `M9-4` (Mouse/Touch/Gamepad gameplay replay + anti-mis-equip + focus recovery), and `M9-5` (`BuildPackage` + zero-authoring manifest + packaged replay) (R3, R4).
   - Extend `UiEditorTests.cs` (`M9-1` Editor authoring, snapshot/breakpoint preview, `T01` round-trip) and `UiMcpTests.cs` (`M9-2` locked `CurrencyBar`/`EquipmentPanel` + scoped `ItemDetailPanel` AI extension + `M9-3` human handoff, 2nd AI narrow-screen pass, stale-revision zero-write, selective undo of only 2nd AI commit, save/reopen) (R3).
   - Extend `Atlantis.Engine.Tests` (`Atlantis.Engine.Tests.csproj` + `Program.cs`): source vs packaged `RpgInventoryModule` replay parity, `O(visible)` pool check, Release `0 B/frame` steady state (600 frames on 1,000 items), 200-reload zero-leak (`X-2`), live Vulkan `live-ui-batches` (`VVL=0`), and keep `RuinsAdventure` (`T02`) / `TimedRacing` (`T03`) green (R4).
   - Populate measured metrics into `baselines/m9_inventory_baseline.json`, run all 24 CTests + Release `0 B` + Avalonia `--ui-smoke` + `--gate --applies`, and open PR.

## Files / Modules Touched (expected)

- **Official Sample (`examples/csharp/RpgInventory/` — new):**
  - `atlantis.project.json`
  - `assets/asset_catalog.txt`, `assets/meshes/pedestal.mesh.txt`, `assets/scenes/inventory_stage.scene.txt`
  - `assets/ui/ui_catalog.json`, `assets/ui/inventory_screen.ui.json`, `assets/ui/components/ItemSlot.ui_component.json`, `assets/ui/themes/RpgDark.ui_theme.json`, `assets/ui/fonts/*`
  - `src/GameLogic/GameLogic.csproj`, `src/GameLogic/RpgInventoryDataset.cs`, `src/GameLogic/RpgInventoryState.cs`, `src/GameLogic/RpgInventoryModule.cs`
  - `src/Launcher/Launcher.csproj`, `src/Launcher/Program.cs`
  - `baselines/m9_inventory_baseline.json`
- **Tests & Docs:**
  - `tests/csharp/Atlantis.Ui.Tests/UiM9RpgInventoryTests.cs` (new), `tests/csharp/Atlantis.Ui.Tests/Program.cs`
  - `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`
  - `src/mcp/tests/Atlantis.Mcp.Tests/UiMcpTests.cs`
  - `tests/csharp/Atlantis.Engine.Tests/Atlantis.Engine.Tests.csproj`, `tests/csharp/Atlantis.Engine.Tests/Program.cs`
  - `docs/specs/0267-ui-m9-rpg-inventory-official-sample.md`, `docs/adr/0304-ui-m9-rpg-inventory-sample-architecture-and-m10-baseline.md`, `docs/plans/0267-ui-m9-rpg-inventory-official-sample.md`, `docs/specs/README.md`

## Sequencing & Dependencies

1. Author `examples/csharp/RpgInventory/` UI catalog, component, theme, font, and `inventory_screen.ui.json` first and validate cleanly.
2. Implement `RpgInventoryDataset`, `RpgInventoryState`, `RpgInventoryModule`, and `Launcher`.
3. Implement `UiM9RpgInventoryTests`, Editor `M9-1`, MCP `M9-2`/`M9-3`, and Engine/Vulkan/Release `M9-4`/`M9-5` suites.
4. Record measured metrics in `baselines/m9_inventory_baseline.json`, run full verification gate, and open PR.

## Verification Checklist

- [x] **M9-1 Designer Authoring (`UiEditorTests`, `UiM9RpgInventoryTests`):** `InventoryScreen` built with `ItemSlot@1.0.0` (`sha256:113b08e684dcfcbebef6370968d99c845d87188104d2830bf1305d2489c04c87`), switches `Empty` (0) / `Single` (1) / `Full1000` (1,000) without JSON edits, scroll + category filter keeps exact detail business ID, component version/digest/overrides preserved, `T01` byte-identical round-trip (`editor_app: camera convention` 1,614/1,614 passed).
- [x] **M9-2 AI Extension & M9-3 Human Handoff (`UiMcpTests`):** Closed 9-tool MCP tier preserved; `CurrencyBar` & `EquipmentPanel` locked (`Subtree`), AI edits authorized `ItemDetailPanel` only (protected regions unchanged); human tweaks AI output, 2nd AI pass adapts narrow screen, stale `expectedRevision` writes 0 bytes, selective undo reverts ONLY 2nd AI pass preserving 1st AI + human edits, save/reopen remains editable (`mcp: ui authoring tools` 123/123 passed).
- [x] **M9-4 Gameplay Replay (`UiM9RpgInventoryTests`, `Atlantis.Engine.Tests`):** Category switch, 1,000-item scroll, select, tooltip, drag-to-occupied-slot + `ConfirmDialog` replace (exactly 1 equip mutation), cancel/disabled/disappeared/key-swap -> 0 mis-equips, focus returns cleanly after modal close; MouseKeyboard/Touch/Gamepad parity verified.
- [x] **M9-5 Standalone Package, Live Vulkan, Zero-Alloc & Regressions (`Atlantis.Engine.Tests`, CTest):** `BuildPackage` produces valid `ui_package_manifest.json` with zero authoring/MCP assemblies (`T09`/`T10`); packaged replay matches source replay; pool stays `O(visible)` (`poolCap=36` at 1,000 items); Release `0 B/frame` steady state (600 frames); live Vulkan `live-ui-batches` (`VVL=0`); 200-reload zero texture leak (`X-2`); `RuinsAdventure` (`T02`), `TimedRacing` (`T03`), Avalonia `--ui-smoke` (`exit=0`), 24/24 CTests, and `--gate --applies` (`applies:false`) clean.

## Rollback Plan

Revert the PR commit(s); zero C++, shader, C ABI, or NuGet changes.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas.
