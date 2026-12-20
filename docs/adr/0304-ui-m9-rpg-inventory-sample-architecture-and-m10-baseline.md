# ADR 0304: UI-M9 Official RPG Inventory Sample Architecture and M10 Comparison Baseline

- **Status:** Accepted
- **Date:** 2026-12-21
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-21 (joint Spec 0267 + ADR 0304 + Plan 0267 sign-off)
- **Related Spec:** [Spec 0267](../specs/0267-ui-m9-rpg-inventory-official-sample.md)

## Context

Completing M8.1–M8.6 delivers all building blocks for complex game UI, but Blueprint Ch. 22 requires an official, playable RPG Inventory & Equipment project validating manual authoring, scoped AI co-editing, human handoff with selective undo, complex gameplay replays, and standalone packaging — and producing a deterministic baseline for M10 efficiency measurements.

## Decision

1. **Official standalone sample under `examples/csharp/RpgInventory/`:** Follow the `RuinsAdventure`/`TimedRacing` project layout (`atlantis.project.json`, `assets/ui/`, `src/GameLogic/`, `src/Launcher/`, `baselines/`) with zero C++, shader, C ABI, or NuGet additions; reuse existing SIL OFL 1.1 CJK font assets so the project packages self-contained via `UiProjectPackager.BuildPackage`.
2. **Strict UI-intent / GameLogic-authority boundary:** UI widgets (`InventoryGrid`, `EquipmentPanel`, `ItemTooltip`, `DragPreview`, `ConfirmDialog`) never mutate item lists, counts, or equipment slots. They emit selection, drag-drop, and dialog confirm/cancel intents via `UiActionQueue`; `RpgInventoryState` / `RpgInventoryModule` validate equip, replace, consume, disabled, and disappeared-item rules and push authoritative snapshots back through `UiDataContext`.
3. **Deterministic 0 / 1 / 1,000 dataset snapshots & SHA-256 digests:** `RpgInventoryDataset` generates fixed-seed (`20261221`) `Empty`, `Single`, and `Full1000` datasets (including duplicate-name distinct-ID items, disabled items, ultra-long EN/zh-CN names, and removable items) with canonical SHA-256 digests so replays and M10 comparisons stay reproducible across runs.
4. **Versioned M10 comparison baseline (`baselines/m9_inventory_baseline.json`):** Record dataset digests, `ItemSlot@1.0.0` digest, `O(visible)` pool metrics, `0 B/frame` steady-state allocation, 200-reload invariants, and M9-1..M9-5 acceptance evidence directly inside the official sample repository.

## Consequences

### Positive

- Exercises all M1–M8.6 subsystems together in one real standalone project rather than isolated synthetic fixtures.
- Preserves clean `Atlantis.Ui.Core` runtime boundaries (`GameLogic` references zero authoring/MCP assemblies).
- Establishes a reproducible, versioned baseline for M10 paired human/AI efficiency benchmarks.

### Negative / Trade-offs

- Adds ~80 KB of self-contained UI/font/scene sample assets under `examples/csharp/RpgInventory/`.
