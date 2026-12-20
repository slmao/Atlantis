# Spec 0237: UI Core Document Format, Widget Schema & Single-Writer Authoring Foundation (UI-M1)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0237](../plans/0237-ui-document-schema-and-authoring-foundation.md)
- **Approval:** slmao, 2026-12-20 (joint M1+M2 human sign-off authorizing implementation)
- **Related ADR(s):** [ADR 0125](../adr/0125-out-of-process-editor-platform-and-uniform-client-interface.md), [ADR 0138](../adr/0138-agent-tool-layer-host.md), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0251](../adr/0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md), [ADR 0254](../adr/0254-hud-rendergraph-overlay-and-xaudio2-audio-host.md), [ADR 0278](../adr/0278-ui-managed-assembly-boundary-and-single-writer-session.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **UI-M1**: pure-managed `Atlantis.Ui.Core` + `Atlantis.Ui.Authoring` assemblies, canonical `atlantis.ui/1` document codec & base widget schemas, single-writer transactional authoring (`UiAuthoringSession`) with loopback transport (`atlantis.ui_authoring/1`) + `Atlantis.Ui.Cli`, and a minimal `Atlantis.Engine` `IHudView` probe.

## Problem & Goals

- Today Atlantis only has immediate-mode ASCII HUD (`IHudView`/`MenuScreen`/`HudHost`, [Spec 0213](0213-m3-hud-menus-and-windows-audio.md)) with hard-coded C# coordinates and no persistent UI format, shared widget schema, or human+AI single-writer session.
- **Goals:** Lock down the UI document format, widget schema, optimistic-revision transaction/undo semantics (`r42 → r45`), loopback transport, and Core-vs-Authoring assembly isolation before GPU rendering ([Spec 0238](0238-ui-runtime-layout-cjk-input-and-batched-rendering.md)), Editor canvas (UI-M3), or MCP tools (UI-M5).

## Non-Goals

- No layout engine, CJK text/font baking, input routing, or Vulkan/C ABI rendering ([Spec 0238](0238-ui-runtime-layout-cjk-input-and-batched-rendering.md)).
- No Avalonia UI panels (UI-M3), runtime component expansion/themes/controllers (UI-M4), MCP tool registration (UI-M5), or `atlantis_project` CLI changes (UI-M6).
- No in-game UI editing, UGC scripting VM, or modifications to legacy `IHudView`/`MenuScreen`/`HudHost` or sample games.

## Requirements

- **R1 — Pure-Managed Assembly Split:**
  - Add `Atlantis.Ui.Core`, `Atlantis.Ui.Authoring` (depends on `Core` only), and `Atlantis.Ui.Cli` (`Exe`, depends on `Authoring` + `Core`) under `src/csharp/`: `net10.0`, zero NuGet, zero `unsafe`/P/Invoke, zero Avalonia, AOT/trim-safe, `InvariantGlobalization=true` safe.
  - `Atlantis.Engine` references `Atlantis.Ui.Core` only — never `Atlantis.Ui.Authoring` (enforced by `tests/csharp/check_csharp_rules.cmake`).
  - Wire all three into `src/csharp/CMakeLists.txt`.

- **R2 — `atlantis.ui/1` Schema, Base Widget Catalog & Canonical Codec:**
  - Root fields: `schema` (`"atlantis.ui/1"`; future versions `"atlantis.ui/N"` with `N > 1` open read-only with `UnsupportedSchemaVersion`), `id`, `canvas` (`reference: [w, h]`, `fit: contain|stretch|none`, `respectSafeArea`), optional `theme` (`Name@SemVer` + optional `digest`), `root` (`UiNode`).
  - `UiNode`: unique persistent `id`, mutually exclusive `type` (base widget) or `component` (`Name@SemVer` + optional `digest`), optional `props` (`bool|int64|double|string|vec2|vec4|enum|string[]`), `overrides` (`partId -> prop -> value`), `slots` (`slotName -> UiNode[]`), `children` (`UiNode[]`, base containers only), `bindings` (`targetPort -> sourcePort`), `events` (`event -> { action }`).
  - Exclude transient state from `.ui.json`: computed rects, focus/pointer, locks, selection, actor metadata, undo history.
  - Canonical UTF-8 (no BOM, LF, sorted keys, `InvariantCulture` shortest round-trip floats, child/slot order preserved) so unmodified load → save is byte-identical (`T01`).
  - `UiWidgetCatalog.Default` declares typed schemas, defaults, ranges, events, and parent-controlled layout rules for `Panel`, `Text`, `Image`, `Button`, `ProgressBar`, `Stack`, `ScrollView`, plus zero-load registration for project component/slot/port descriptors.

- **R3 — Single-Writer `UiAuthoringSession`, Transactions, Concurrency & Selective Undo:**
  - Per-document monotonic `revision` (`ulong`, starts at `1`), session-only `UiLockSet` (`position|content|style|subtree`), bounded `requestId` receipt ring (default 256), and transaction history.
  - Closed ops (`UiOperation`): `Insert` (with `$ref`), `Move`, `Reorder`, `Delete`, `SetProperty`, `ClearOverride`, `BindData`, `BindAction`, `Unbind`, `SetLock`.
  - `Propose`/`Validate` execute on a deep copy with zero live mutation, returning diff, diagnostics, and `$ref` map.
  - `Commit(documentId, expectedRevision, requestId, actor, scope?, ops)`:
    - Duplicate `requestId`: return cached receipt if canonical payload hash matches, else `RequestIdConflict`.
    - Mismatched `expectedRevision`: zero writes, return `StaleRevision` + `currentRevision`.
    - Atomic apply-on-copy: mint persistent IDs (`n_<hex>`) for `$ref` only on commit; validate targets, schema/bounds, `LockedTarget`, `ScopeViolation`, `SlotOccupied`/`SlotTypeMismatch`, `LayoutControlledProperty`, `MissingBinding`/`UnknownPort`; re-check revision before swapping draft. Zero `$ref` leakage on failure.
  - Structured diagnostics: `{ code, severity, nodeId?, partId?, property?, slot?, currentRevision, message, suggestion }`.
  - Forward-revision `Undo`/`Redo`: every undo/redo commits a new advancing revision. Selective undo of an earlier transaction (e.g. AI `r44` undone at `r45` while keeping manual `r43`) verifies target-path disjointness against later edits and refuses conflicts with `UndoDependencyConflict` unless cascade is confirmed.
  - Atomic `Save(path)` (`temp + move`) checks on-disk SHA-256 against `lastSavedSha256`; mismatch refuses silent overwrite with `ExternalFileModified`.

- **R4 — Loopback Transport (`atlantis.ui_authoring/1`), `Atlantis.Ui.Cli` & Minimal HUD Probe:**
  - `UiAuthoringServer` (`127.0.0.1:0`, single-writer serialized queue, per-session random bearer token, `ui-session.json` discovery file with port/token/pid/projectRoot) and `UiAuthoringClient` in `Atlantis.Ui.Authoring`, exposing `ui.new`, `ui.open`, `ui.describe`, `ui.read`, `ui.propose`, `ui.validate`, `ui.commit`, `ui.receipt`, `ui.undo`, `ui.redo`, `ui.save`.
  - `Atlantis.Ui.Cli` supports direct local file operations and `--session <ui-session.json>` loopback attach.
  - `Atlantis.Engine.UiDocumentHudProbe` (using `Atlantis.Ui.Core` only) renders a saved `race-hud` timer `Text` node via untouched `IHudView`.

- **Non-Functional:** `< 5 ms` parse/validate for 200 nodes in Release; bounded 256-entry history/receipt rings; single-threaded `UiAuthoringSession` (externally serialized by `UiAuthoringServer`); Windows & Android compatible for `Atlantis.Ui.Core`.

## Architectural Impact

**Yes** — [ADR 0278](../adr/0278-ui-managed-assembly-boundary-and-single-writer-session.md) (Accepted): `Atlantis.Ui.Core` / `Atlantis.Ui.Authoring` boundary, `atlantis.ui/1` format, and loopback `atlantis.ui_authoring/1` single-writer session protocol.

## Alternatives Considered

- **Shared `<Compile Include>` source files:** Rejected — duplicates CLR type identities and weakens Core-vs-Authoring isolation.
- **Host UI authoring inside C++ `atlantis_runtime` (`atlantis.remote/1`):** Rejected — duplicates C# UI validation in C++ and couples 2D UI editing to a live Vulkan process.
- **File polling without live session server:** Rejected — cannot share unsaved drafts, locks, or selective undo across Editor and CLI/MCP.

## Verification Plan

1. `csharp: rules`: zero NuGet, zero `unsafe`/P/Invoke in UI assemblies, `Atlantis.Engine` does not reference `Atlantis.Ui.Authoring`.
2. `ui-codec-schema` (`T01`): byte-identical canonical round-trip, stable IDs/overrides/slots/bindings/events, read-only `atlantis.ui/2`.
3. `ui-session-concurrency` (`T06`): `r42 → r43 → stale r42 (StaleRevision) → r44 → r45 (selective undo preserving r43)` in-process and over loopback, plus `SlotOccupied`, `LayoutControlledProperty`, `UndoDependencyConflict`.
4. `ui-session-atomicity` (`T07` core): mid-tx rollback with zero `$ref` leak, `LockedTarget`, `ScopeViolation`, `MissingBinding`, `requestId` idempotency / `RequestIdConflict`, `ExternalFileModified`.
5. `ui-hud-probe`: `Atlantis.Ui.Cli` edits + saves `race-hud` → `UiDocumentHudProbe` renders via `HeadlessHudView`; `ctest -L csharp` passes 100%.

## Risks & Future Work

- SDK staging of `Atlantis.Ui.Core.dll` lands with UI Runtime in [Spec 0238](0238-ui-runtime-layout-cjk-input-and-batched-rendering.md).
- Unblocks UI-M2 ([Spec 0238](0238-ui-runtime-layout-cjk-input-and-batched-rendering.md)), UI-M3 (Editor), UI-M4 (Components/Samples), UI-M5 (MCP/AI), and UI-M6 (Packaging).
