# Spec 0249: UI Production Stability, Validation Parity & End-to-End Acceptance (UI-M7)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Approval:** slmao, 2026-12-20 (joint sign-off authorizing UI-M7 implementation, verification, and PR)
- **Related Plan(s):** [Plan 0249](../plans/0249-ui-production-stability-and-e2e-acceptance.md)
- **Related ADR(s):** [ADR 0278](../adr/0278-ui-managed-assembly-boundary-and-single-writer-session.md), [ADR 0279](../adr/0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md), [ADR 0282](../adr/0282-ui-editor-model-boundary-combined-undo-and-preview-parity.md), [ADR 0283](../adr/0283-ui-component-overrides-state-controllers-and-zero-load-data-catalog.md), [ADR 0285](../adr/0285-ui-mcp-tool-tier-scoped-auto-commit-and-bounded-repair.md), [ADR 0286](../adr/0286-ui-visual-animations-virtual-scroll-and-sdk-ui-tool-pipeline.md), [ADR 0290](../adr/0290-ui-unified-validation-preview-atlas-and-authorization-policy.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **UI-M7** against review baseline `4a5b6652`: close all 12 production-stability defects (`P0-01`–`P0-03`, `P1-01`–`P1-08`, `P2-01`) across runtime font/texture rendering, single-writer authoring/concurrency, editor parity, input/virtual-list unification, and CLI/packaging checks, then pass end-to-end **Scenarios A, B, C** and **T01–T10** on Windows Vulkan + real Avalonia + real MCP stdio.

## Problem & Goals

- Post-M6 audit on `4a5b6652` uncovered 12 gaps where designer view, AI receipt, and live game behavior diverge (placeholder font quads, cross-thread server error after commit, preview errors bypassed on commit, drag/redo silent overwrites, `Stack`-trapped `RaceHUD.timer`, missing catalog auto-load, solid-block canvas rendering, stale disabled-button state, disconnected wheel/virtual-list scroll, lax binding validation, and CLI file-mode duplicate inserts).
- **Goals:** Fix all 12 items under existing assembly boundaries (zero new NuGet packages, zero C++/shader/C ABI changes), verify every regression with a failing-before/passing-after repro, and record full Scenario A/B/C + `T01–T10` evidence.

## Non-Goals

- No new C++, Vulkan shader, RHI, or C ABI surface changes.
- No new NuGet packages or relaxations of `allowed_packages.txt`.
- No in-game UI editor, UGC platform, or Android device sign-off (Android remains explicitly marked pending real-device validation).

## Requirements

### P0 — Blocking Production Fixes
- **R1 (`P0-01`) Real `.afont` Atlases & Runtime `IUiTextureResolver`:**
  - Bake redistributable SIL OFL 1.1 CJK+Latin `.afont.json` + RGBA8 PNG pages (+ `LICENSE`) via `atlantis_font_baker`, referenced by `RuinsAdventure` and `TimedRacing` (plus fallback glyphs, zero `MissingGlyph` on sample EN/zh-CN text).
  - Add pure-managed `UiAssetTextureResolver` in `Atlantis.Engine` (minimal built-in PNG RGBA8 decoder or uncompressed atlas loader — zero NuGet) that caches GPU texture handles by asset version/hash via `IUiView.UploadTextureRgba8`, binds real glyph/image/9-slice textures, and releases every GPU handle deterministically on shutdown/reload (`0` leaked handles across 200 reload cycles).
- **R2 (`P0-02`) Decoupled Commit Receipts & UI-Thread Dispatch:**
  - `UiAuthoringServer` updates draft, history, and cached receipt atomically inside `_writerLock` and emits `DocumentChanged` outside the request error `try/catch` (subscriber faults never convert a committed receipt into `InvalidRequest`).
  - Avalonia shell (`UiEditorWindow` & panels) marshals workspace/control refreshes to `Dispatcher.UIThread` with revision-monotonic gating (stale notifications never overwrite newer canvas state), keeping `Atlantis.Editor.Model` Avalonia-free.
- **R3 (`P0-03` + `P1-08`) Unified Expanded Candidate Validation:**
  - Centralize post-expansion validation in `Atlantis.Ui.Core` (`UiDocumentValidator`): validates component resolution (`MissingComponent`), slot types/limits, expanded part targets (no silent fallback to root on unknown part e.g. `timerr.seconds`), part/widget property existence & type compatibility (e.g. rejects string `race.bestLine` on double `gates.value`), required bindings, format strings, action names, and layout-controlled properties (`LayoutControlledProperty` against the **expanded real parent**).
  - Invoke the exact same validator across `UiAuthoringSession.Commit`, `UiPreviewDiffEngine.PreviewTransaction` (`Ok = false` whenever any `Error` diagnostic exists), `UiAutoRepairEngine.ValidateAndRepair` (semantic errors abort immediately with zero writes), `Atlantis.Ui.Cli`, and `UiProjectPackager` (`check-project` / `build-package` reject broken bindings while preserving the previous good package).

### P1 — Co-Editing Protection, Editor Parity & Runtime Input
- **R4 (`P1-01`) Baseline-Revision Drag OCC:**
  - `UiDragSnapController` captures `BaseRevision` and affected node/properties at drag start; `CommitCanvasDrag` submits with `expectedRevision = BaseRevision` (never silently re-reading latest revision). Concurrent edits return `StaleRevision`, preserve the concurrent state, keep drag out of history, and surface conflict diagnostics.
- **R5 (`P1-02`) Descendant Locks, Safe Undo/Redo & Session Authorization Ceiling:**
  - `Delete`, `Move`, `Reorder`, and parent layout edits check locked descendants (`Position`/`Content`/`Style`/`Subtree`) and reject indirect mutations to locked/out-of-scope subtrees with zero writes.
  - `Undo`/`Redo` detect later conflicting edits on touched paths (`UndoDependencyConflict` / `RedoConflict` unless explicitly confirmed), and AI `ui.undo` targets only AI-authored transactions by default.
  - Session enforces an actor/grant ceiling (`UiSessionPolicy`): `UiEditGrant.AutoCommit` defaults to `false` (preview/suggest-only unless explicitly authorized), draft-write and disk-save grants are separate, and MCP requests can only narrow — never widen — session authorization.
- **R6 (`P1-03`) Free-Positioned `RaceHUD` Timer & Expanded Parent Constraint Checks:**
  - Move `RaceHUD@1.2.0` `timer` out of vertical `hudCard` (`Stack`) into the free-positioned `raceRoot` layer with non-overlapping top-right clearance beside `pause`.
  - Validate component `exposedProps` and instance overrides against the expanded parent layout; attempting to override `anchor`/`inset` on a `Stack`-controlled part returns `LayoutControlledProperty`.
- **R7 (`P1-04` + `P1-05`) Shared Catalog Discovery & Textured Avalonia Canvas Parity:**
  - Add shared `UiProjectDiscovery` (`Atlantis.Ui.Core`) used by `Atlantis.Editor` (`--ui` & `MainWindow`), `Atlantis.Ui.Cli`, and `Atlantis.Mcp` to auto-discover and load `ui_catalog.json`, components, themes, fonts, and data ports before opening any `.ui.json` (clearing stale catalog on project switch; never loading `GameLogic`).
  - Upgrade `UiCanvasControl` to render real baked `.afont`/image PNG atlases using exact `UiBatchFrame` UVs, tint colors, scissor clips, and paint order, removing duplicate `DrawRuntimeTexts` overlays so hidden-guide Editor canvas matches live Vulkan layout, line wrapping, and glyphs.
- **R8 (`P1-06` + `P1-07`) Immediate Disable Cleanup & Unified Scroll State:**
  - `UiInstance.SetDisabled(true)` immediately updates `IsInteractable`/`IsFocusable`, clears hover/pressed/pointer/touch captures on that node, and migrates focus to the next valid focusable control (`0` actions from pending click/touch/Enter).
  - Wire `IInputState.WheelDelta` through `UiInputAdapter` and unify scroll state between `UiInputRouter` (wheel + touch drag), `UiInstance.SetScrollOffset`, and `UiVirtualList` (visible window, layout, hit-testing, and row business keys stay synchronized across 1,000+ rows).

### P2 — Session Idempotency & CLI File CAS
- **R9 (`P2-01`) Request-Hash Precedence & CLI File-Digest CAS:**
  - In persistent sessions, lookup `(documentId, requestId, canonicalRequestHash)` **before** checking `expectedRevision` for `commit`, `undo`, `redo`, and `validateAndRepair` (same payload replays original receipt; altered payload returns `RequestIdConflict`).
  - In one-shot CLI `--file` mode, mutating commands require `--file-digest <sha256>` checked inside a critical section before atomic replace (refusing stale writes), and session-dependent `undo`/`redo`/`lock` refuse local file mode with guidance to use `--session`.

### End-to-End Acceptance
- **R10 (Scenarios A, B, C & T01–T10):** Verify Scenario A (author-only create → Playtest → zero-SDK Windows publish), Scenario B (`r42 → r45` real `RaceHUD` co-editing + conflict branches + notification-fault retry), Scenario C (suggest-only default → scoped grant → bad component/binding/lock refusal → narrow overflow auto-repair → requestId replay/conflict), and full `T01–T10` regression matrix (`VVL=0`, zero leaked handles/subscriptions across 200 reload cycles).

## Architectural Impact

**Yes** — [ADR 0290](../adr/0290-ui-unified-validation-preview-atlas-and-authorization-policy.md) (Accepted): unified expanded-tree validation across authoring/preview/packaging, real OFL `.afont` runtime/editor atlas parity, session-enforced preview-by-default AI authorization ceiling, and request-hash-first idempotency with CLI file-digest CAS.

## Verification Plan

1. Failing-before / passing-after unit & integration regressions for all 12 items (`P0-01`..`P2-01`) across `Atlantis.Ui.Tests`, `Atlantis.Engine.Tests`, `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`, and `project_cli_tests`.
2. Real Windows Vulkan `VVL=0` live captures for `RuinsAdventure`, `TimedRacing`, and `UiVirtualList` confirming real `.afont` glyphs, 9-slice/image parity, and zero texture leaks across 200 reloads.
3. End-to-end **Scenarios A, B, C** (including zero-SDK standalone Windows publish without `ATLANTIS_SDK_ROOT` and real MCP stdio client) + refreshed summary verification report.
4. `csharp: rules`, `mcp: package policy`, and `editor_app` package policy checks pass 100%. Performance gate: N/A (zero C++/shader/runtime render-path changes; steady-state `0 B/frame` UI allocations re-verified).
