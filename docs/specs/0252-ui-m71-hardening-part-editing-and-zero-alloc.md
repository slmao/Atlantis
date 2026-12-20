# Spec 0252: UI-M7.1 Security Hardening, Component Part Editing & Runtime Zero-Alloc Parity

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Approval:** slmao, 2026-12-20 (joint sign-off authorizing Spec 0252 + Plan 0252 implementation, verification, and PR; renumbered from 0251 on rebase onto `origin/main` `aae195af`)
- **Related Plan(s):** [Plan 0252](../plans/0252-ui-m71-hardening-part-editing-and-zero-alloc.md)
- **Related ADR(s):** Enforces [ADR 0282](../adr/0282-ui-editor-model-boundary-combined-undo-and-preview-parity.md), [ADR 0283](../adr/0283-ui-component-overrides-state-controllers-and-zero-load-data-catalog.md), [ADR 0286](../adr/0286-ui-visual-animations-virtual-scroll-and-sdk-ui-tool-pipeline.md), and [ADR 0290](../adr/0290-ui-unified-validation-preview-atlas-and-authorization-policy.md) (no new ADR required)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Addresses all 10 verified defects (`A1–A3`, `B1–B2`, `C1–C5`) and remaining end-to-end evidence gaps (`D1–D3`) from the `591e725` M7.1 audit (`Atlantis_UI_System_Blueprint.md` Chapters 15–17), calibrated against `origin/main` (`1e1350a4`, which already delivered Spec 0250's project component palette, `InsertComponent`, and `EN/zh-CN` switching). Zero C++, shader, C ABI, or NuGet changes.

## Goals & Non-Goals

- **Goals:**
  - **M7.1-A (P0 — Session Authorization & Lock Protection):** Fix disjoint scope intersection & preview-only default policy (`A1`), unify indirect layout-shift rejection across direct commit/repair/undo/redo (`A2`), and guard locked interactive controls against input-intercepting occluders (`A3`).
  - **M7.1-B (P0 — Editor Component Part & Slot Authoring):** Unify `instance/part` target resolution across canvas hit, drag-snap, Inspector, and override reset (`B1`), and complete slot-targeted component insertion, extract-selection-to-component (`.ui_component.json`), plus lightweight project theme/asset/controller preview controls (`B2`).
  - **M7.1-C (P1 — Runtime & Tooling Regressions):** Fix `UiVirtualList` recycle capture/focus/shrink desync (`C1`), unify bindable property definitions between validator and evaluator with working `Button.disabled` (`C2`), make project catalog switching atomic on failure (`C3`), include `Scope` and `SafeArea` in idempotency hashes (`C4`), and eliminate per-glyph string allocations in `UiAssetTextureResolver` (`C5`).
  - **M7.1-D (Verification & Evidence):** Close Scenarios A/B/C gaps with real Avalonia pointer-drag verification, hidden-guide Avalonia vs. Windows Vulkan screenshot comparison, Release `0 B` batch-rebuild measurement, 200-reload GPU texture leak check, and refreshed Zero-SDK standalone verification.
- **Non-Goals:**
  - No C++, Vulkan renderer/shader, C ABI, or NuGet (`allowed_packages.txt`) changes; no new MCP tools (closed 9-tool `ui.*` set unchanged).
  - No standalone full-featured Theme Editor or visual State Machine Graph Editor in M7.1 (keep B2 scoped to lightweight selectors/extract-component actions).
  - No Linux RenderDoc workarounds (Phase 1 targets Windows + Android).

## Requirements

1. **R1 (A1 — Disjoint Scope & Preview-Only Defaults):**
   - Distinguish `null` (unrestricted) from empty set (`Count == 0`, deny all) in `UiEditScope`.
   - Evaluate `Caller` and `Ceiling` scopes independently against document subtrees so overlapping and parent-child scopes work accurately while disjoint scopes return `ScopeViolation` with zero writes.
   - Change `UiSessionPolicy` defaults to `AllowAiDraftWrites = false, AllowAiDiskSave = false`. Standalone `Atlantis.Mcp --ui-dir` starts preview-only unless explicitly granted `--ui-allow-writes` and/or `--ui-allow-save` (never implicitly enabling save when only writes are granted).
2. **R2 (A2 + A3 — Unified Protected-Node Layout & Occlusion Guard):**
   - Run shared post-expansion protected-node validation across `Commit`, `Undo`, `Redo`, `PreviewTransaction`, and `ValidateAndRepair` whenever active locks exist.
   - Reject indirect layout shifts or clipping on `Position`/`Subtree`-locked nodes (`LockedTarget`, naming node and viewport).
   - Reject edits that place an interactive occluder over a locked interactive control's effective hit area (sampling center + inset corners via Core hit-testing), while permitting non-interactive decorative overlays (`IsInteractive == false`).
3. **R3 (B1 — Unified Component Part Mapping in Editor):**
   - Resolve expanded part IDs (`instance/part`, e.g., `race/timer`) into `(instanceNode, partId, templatePart, expandedParent, allowedOverrideProps)` shared by canvas hit, `UiDragSnapController`, `UiInspectorProjection`, and `UiEditorWorkspaceModel`.
   - Dragging a free-positioned template part (e.g., `race/timer`) on the canvas records drag-start `baseRevision`, updates the Inspector live, and commits one instance override transaction (`SetProperty` with `partId`) without modifying the shared `.ui_component.json`; `Stack`-controlled parts still refuse drag cleanly.
4. **R4 (B2 — Slot Insertion, Component Extraction & Lightweight Authoring Controls):**
   - Add slot discovery (`GetAvailableSlots`) and UI slot targeting when inserting project components (defaulting to an instance's open slot such as `stats` on `RaceHUD@1.2.0`) so inserting `Counter@1.0.0` binds `value` atomically in one transaction.
   - Add `ExtractSelectionToComponent` in `Atlantis.Editor.Model` (+ toolbar/hierarchy trigger) saving a valid `.ui_component.json` under `<catalogDir>/components/`, reloading catalog, and optionally replacing the selection with an instance.
   - Add lightweight document theme selector, project asset import (fonts/images copy + catalog refresh), and preview controller-page switcher (e.g., `hasSave` / `noSave`) in `UiEditorWorkspaceModel` and `UiEditorWindow`.
5. **R5 (C1 — Virtual List Recycle Focus, Capture & Shrink Sync):**
   - Sync `_container.ScrollOffsetY` on `SetItemCount` shrink.
   - Cancel stale pointer press / touch capture in `UiInputRouter` whenever a pooled row is rebound to a different logical index.
   - Track keyboard focus by logical index / business key so scrolling never fires an adjacent recycled row on `Enter` and focus restores cleanly when the focused item remains visible.
6. **R6 (C2 — Single Bindable Property Contract & `Button.disabled`):**
   - Centralize supported bindable `(widgetType, propName)` rules in `Atlantis.Ui.Core.Bindings.UiBindableProperties` shared by `UiDocumentValidator` and `UiBindingEvaluator`.
   - Implement `Button.disabled` binding (wired to `UiInstance.SetDisabled` so focus/press/capture clear immediately) and `opacity` numeric binding; reject unsupported bindable properties consistently in commit, check, build, and publish without replacing the last valid package.
7. **R7 (C3 — Transactional Project Catalog Switching):**
   - Load candidate `ui_catalog.json` into a staging object before mutating `UiEditorWorkspaceModel` state; on malformed/failed catalog load, preserve the previous workspace document, catalog, selection, and history untouched and report diagnostics.
8. **R8 (C4 — Canonical Request Hash Covering `Scope` & `SafeArea`):**
   - Include canonicalized `Scope` (`AllowedNodeIds`, `AllowedProperties`, `AllowBindings`, `AllowStructure`, preserving `null` vs. empty) in `UiAuthoringProtocol.SerializeCommitRequestPayload`.
   - Include each viewport's `SafeArea` (`Left,Top,Right,Bottom`) and policy/grant write flags in `UiAuthoringSession.ComputeAutoRepairHash`; reusing `requestId` with changed scope or safe-area returns `RequestIdConflict`.
9. **R9 (C5 — Zero-Alloc Atlas Font-Page Lookup):**
   - Replace per-glyph string key formatting in `UiAssetTextureResolver.ResolveFontPage` with a value-type `readonly record struct` cache key (`(UiFontAsset, int)` + versioned fallback), eliminating managed heap allocations during steady-state `UiBatchBuilder` rebuilds (`0 B` average over 1,000 forced rebuilds after 200 warmup in Release).

## Architectural Impact

**No new ADR required.** All changes stay strictly inside existing module boundaries (`Atlantis.Ui.Core`, `Atlantis.Ui.Authoring`, `Atlantis.Engine`, `Atlantis.Mcp`, `Atlantis.Editor.Model`, `Atlantis.Editor`) and enforce already-accepted [ADR 0282](../adr/0282-ui-editor-model-boundary-combined-undo-and-preview-parity.md), [ADR 0283](../adr/0283-ui-component-overrides-state-controllers-and-zero-load-data-catalog.md), [ADR 0286](../adr/0286-ui-visual-animations-virtual-scroll-and-sdk-ui-tool-pipeline.md), and [ADR 0290](../adr/0290-ui-unified-validation-preview-atlas-and-authorization-policy.md).

## Verification Plan

1. **Automated Unit & Integration Tests:**
   - `Atlantis.Ui.Tests`: A1 (overlap, parent-child, disjoint, draft-only, preview-only defaults), A2 (indirect `Stack` shift blocked on commit/repair/undo/redo), A3 (interactive occluder blocked vs. decorative overlay allowed), C1 (scroll release, focus key `k500`, shrink to 2 rows), C2 (`Button.disabled` runtime + unsupported binding rejected in commit/package), C4 (scope & safe-area `RequestIdConflict`).
   - `Atlantis.Engine.Tests`: C5 Release allocation benchmark (`200` warmup + `1000` forced rebuilds = `0 B/rebuild` with real `.afont` resolver + 200-reload texture count stability).
   - `Atlantis.Editor.Tests`: B1 (`race/timer` selection, drag-snap OCC, Inspector projection, override reset, template untouched), B2 (slot insert `stats` + `Counter@1.0.0`, `ExtractSelectionToComponent`, theme/controller switch), C3 (normal → malformed catalog → fixed recovery).
   - `Atlantis.Mcp.Tests`: A1 standalone MCP preview-only default + explicit `--ui-allow-writes` / `--ui-allow-save`, A2/A3/C4 end-to-end stdio checks, plus deterministic Scenario C full loop.
2. **Gate & Live Desktop / Vulkan Parity Verification:**
   - Full CTest (`csharp: rules`, `ui:*`, `engine:*`, `mcp:*`, `editor_app:*`) + `Atlantis.Editor.exe --ui-smoke`.
   - Real Avalonia pointer drag on `race/timer` (`r42 → r43 → r44 → r45`), hidden-guide Avalonia vs. Windows Vulkan live screenshot comparison (`VVL=0`), and refreshed Zero-SDK standalone launch.
