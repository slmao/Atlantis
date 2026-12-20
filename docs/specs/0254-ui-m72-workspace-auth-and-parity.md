# Spec 0254: UI-M7.2 Multi-Document Draft Isolation, In-Editor AI Authorization & Interaction Parity

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Approval:** slmao, 2026-12-20 (joint sign-off authorizing Spec 0254 + Plan 0254 implementation, verification, and PR)
- **Related Plan(s):** [Plan 0254](../plans/0254-ui-m72-workspace-auth-and-parity.md)
- **Related ADR(s):** Enforces [ADR 0282](../adr/0282-ui-editor-model-boundary-combined-undo-and-preview-parity.md), [ADR 0283](../adr/0283-ui-component-overrides-state-controllers-and-zero-load-data-catalog.md), [ADR 0285](../adr/0285-ui-mcp-tool-tier-scoped-auto-commit-and-bounded-repair.md), [ADR 0286](../adr/0286-ui-visual-animations-virtual-scroll-and-sdk-ui-tool-pipeline.md), and [ADR 0290](../adr/0290-ui-unified-validation-preview-atlas-and-authorization-policy.md) (no new ADR required)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Closes all 9 verified defects (`72-P0-01`–`72-P0-04`, `72-P1-01`–`72-P1-05`) and remaining end-to-end exit criteria (`Scenarios A–C`, `X-1`–`X-4`) from the `3ef6add` M7.2 audit (`Atlantis_UI_System_Blueprint.md` Chapters 18–20). Zero C++, shader, C ABI, or NuGet changes; closed 9-tool `ui.*` MCP surface unchanged.

## Goals & Non-Goals

- **Goals:**
  - **M7.2-A (`72-P0-01`):** Per-document draft, revision, selection, lock, and undo-history isolation across tab switches, repeated `New`, close-dirty confirmation, save failures, and external disk change checks.
  - **M7.2-B (`72-P0-02`):** Live in-editor AI authorization & revocation controls (`Preview-Only` / `Selected Target` / `Current Document` + independent `Allow Save`), bound to `(project, docId, targetIds, allowedOps)`, non-transferable across tabs, and queryable via existing `ui.describe`.
  - **M7.2-C (`72-P0-03`, `72-P1-01`, Scenario A):** Explicit candidate selection for ambiguous required component bindings (never silently picking `race.lapSeconds`), transactional `.afont.json` + atlas PNG dependency import with rollback on missing pages, and minimal in-editor `saveState` (`noSave`/`hasSave`) + bilingual label authoring.
  - **M7.2-D (`72-P0-04`, `72-P1-02`–`72-P1-05`):** Exact 2D effective-rect partition occlusion guard (blocking partial strip occluders), static localization decoupled from non-text bindings (`disabled`/`opacity`), explicit vs. restored `UiVirtualList` focus separation, in-place business-key swap capture cancellation, and auto-repair coverage for newly inserted overflowing `Text` & exposed component parts in the same transaction.
  - **M7.2-E (Verification & Exit):** Scenarios A/B/C through official UI controls and real MCP stdio (no test policy injection for formal pass), real Vulkan GPU 200-reload texture/subscription check (`X-2`), RenderDoc probe attribution (`X-4`), and refreshed Zero-SDK verification.
- **Non-Goals:**
  - No M8 feature expansion (`Grid`, `Toggle`, `Slider`, `Dropdown`, `InputField`, `Modal`, Timeline, DragDrop, Gamepad).
  - No C++, Vulkan shader, C ABI, or NuGet (`allowed_packages.txt`) changes; no new MCP tools.

## Requirements

1. **R1 (`72-P0-01` — Multi-Document Workspace & Draft Protection):**
   - Key open editor tabs by `(projectKey, documentId / canonicalBackingPath)` so switching tabs activates existing in-session state without reloading from disk or resetting revision, dirty state, selection, locks, or undo history.
   - Generate unique IDs on repeated `NewDocument` (`untitled-ui`, `untitled-ui-2`, ...).
   - Closing a dirty document offers **Save / Discard / Cancel** (Cancel or failed Save preserves the draft intact). Reopening/reloading checks disk SHA-256 against `LastSavedSha256` and surfaces external changes before overwriting.
   - Undo/Redo strictly targets the active document without affecting other open tabs.
2. **R2 (`72-P0-02` — In-Editor AI Authorization, Revocation & Context Discovery):**
   - Extend `UiSessionPolicy` additively with `AuthorizedProjectRoot`, `AuthorizedDocumentId`, and `AllowedOperations` (`IReadOnlySet<UiOpKind>?`). Reject AI writes/saves whenever target project, document, node/part scope, or operation kind falls outside the active grant.
   - Expose live authorization controls in `UiEditorWindow` (both `--ui` and `MainWindow` `--project` entry): mode selector (`Preview-Only`, `Selected Target`, `Current Document`), independent `Allow Disk Save` toggle, and one-click `Revoke`; top-right loopback pill reflects the live policy.
   - Switching to another document never transfers authorization to the new document; revoking immediately blocks subsequent commits before execution.
   - Enrich existing `ui.describe` response additively with `activeDocument`, `selectedNodeId`, `policy` (live effective permissions & scope ceiling), component `requiredBindings` metadata, and active document instance slots.
3. **R3 (`72-P0-03` — Explicit Required Binding Resolution):**
   - Expose `GetRequiredBindingCandidates(componentSpecifier)` on `UiEditorWorkspaceModel` returning each required binding's expected `UiBindingSemantic` and compatible `UiCatalogDataPort` candidates (`Name`, `Kind`, `SampleValue`).
   - `InsertComponent` auto-binds only when a required port has an explicit caller binding, a declared unique component default, or exactly one compatible catalog port; when multiple compatible ports exist (e.g., `race.lapSeconds` vs. `race.remainingGates`), headless insert fails cleanly with a diagnostic targeting the binding field and the UI opens a compact port-picker dialog (Cancel commits zero nodes).
4. **R4 (`72-P1-01` & Scenario A — Atomic Font/Asset Import & Minimal Menu State Authoring):**
   - `ImportAssetFile` for `.afont.json` parses all referenced `pages[]`, verifies every PNG exists beside the source manifest, stages files + `ui_catalog.json` update, validates via `LoadProjectCatalog`, and rolls back all staged files and catalog edits on failure (reporting the exact missing page). Raw `.ttf`/`.otf` imports fail cleanly noting `atlantis_font_baker` is required first.
   - Add minimal controller/localization authoring helpers in `UiEditorWorkspaceModel` (`SetControllerDefinition` / `RemoveController`, plus Inspector `textKey`/`labelKey` & `Controllers` compact editor) so a bilingual menu with `saveState` (`noSave` / `hasSave` visibility rules) can be authored without hand-editing JSON.
5. **R5 (`72-P0-04` — Exact 2D Partition Occlusion & Clip Guard):**
   - Replace 5-point sampling in `UiPreviewDiffEngine.TryDetectHitOcclusion` with exact 2D axis-aligned rectangular partitioning of each protected interactive node's clipped effective area (`beforeEff` split by `afterEff` and every overlapping interactable node in paint order).
   - Reject any commit/preview/repair/undo/redo where any non-empty sub-region of a locked interactive node loses top-level hit-test identity or click action (including narrow partial strips and clipping), reporting occluder ID, protected node ID, and viewport; non-interactive decorations (`IsInteractable == false`) remain allowed.
6. **R6 (`72-P1-02` — Static Localization Independent of Non-Text Bindings):**
   - Register static `textKey` / `labelKey` localization in `UiBindingEvaluator` whenever no text-producing binding (`UiBindingApplyMode.Text`) targets the node, so adding `disabled`, `visible`, `opacity`, or `controller.*` bindings never reverts localized labels to raw resource keys.
7. **R7 (`72-P1-03` & `72-P1-04` — Virtual List Explicit Focus & In-Place Key-Swap Safety):**
   - Separate explicit `FocusIndex(index)` from scroll-time router focus capture (`SyncVisibleWindow(forceRebind, captureRouterFocus)`) so consecutive `FocusIndex(500)` → `FocusIndex(499)` focuses `k499`; shrinking `SetItemCount` clears router/list focus when out of range.
   - Track captured `RuntimeItemKey` on pointer press and touch began in `UiInputRouter`; during `UiVirtualList.SyncVisibleWindow` rebinding (including same-index `forceRebind` dataset swaps), cancel press/touch capture whenever `BoundVirtualIndex` OR `RuntimeItemKey` changes, and re-verify matching key on pointer/touch release (same key with updated label still fires once).
8. **R8 (`72-P1-05` — Auto-Repair for Newly Inserted Overflowing `Text` & Exposed Parts):**
   - Pass the projected candidate `UiDocument` and `MintedRefs` reverse map into `UiAutoRepairEngine.TryAppendLayoutRepairs` so newly inserted overflowing `Text` nodes in the same transaction map back to their `Insert` op (merging `wrap=word` + adjusted height or appending a ref-targeted `SetProperty`) and exposed component parts emit valid instance overrides.
   - Always emit non-empty diagnostics (target, reason, attempts used, remaining budget) when repair cannot proceed (unexposed part, locked, out-of-scope, or budget exhausted) with zero writes.

## Architectural Impact

**No new ADR required.** All changes stay within existing managed module boundaries (`Atlantis.Ui.Core`, `Atlantis.Ui.Authoring`, `Atlantis.Mcp`, `Atlantis.Editor.Model`, `Atlantis.Editor`) and enforce already-accepted ADRs `0282`, `0283`, `0285`, `0286`, and `0290`. `Atlantis.Editor.Model` remains 100% Avalonia-free.

## Verification Plan

1. **Automated Unit & Integration Tests:**
   - `Atlantis.Ui.Tests`: `72-P0-01` multi-doc session isolation, `72-P0-02` project/doc/op-bound policy & revocation, `72-P0-04` narrow strip (`26×38` at `[72,18]`) partial occlusion vs. decorative overlay, `72-P1-02` `disabled` + `zh-CN`/`en` localization matrix, `72-P1-03` consecutive `FocusIndex(500→499)` & shrink-to-2 focus clearing, `72-P1-04` same-index key swap (`k0→replacement0`) mouse & touch cancel vs. same-key text update, `72-P1-05` same-tx newly inserted overflowing `Text` repair & budget exhaustion diagnostics.
   - `Atlantis.Editor.Tests`: `72-P0-01` tab round-trip preserving r2/selection/history & dirty-close cancel, `72-P0-02` live workspace authorization grant/revoke & non-transfer across tabs, `72-P0-03` ambiguous `Counter@1.0.0` binding candidates & explicit `race.remainingGates`, `72-P1-01` transactional `.afont.json` + missing PNG page rollback, Scenario A minimal `saveState` menu creation.
   - `Atlantis.Mcp.Tests`: live stdio `ui.describe` reporting selection/slots/policy, window-granted draft write / revoke / separate save grant, `72-P0-04` partial occluder refusal, `72-P1-05` newly inserted overflowing `Text` auto-repair.
   - `Atlantis.Engine.Tests`: Release `0 B` C5 check + **real Vulkan GPU 200-reload/destroy texture & subscription leak test (`X-2`)**.
2. **End-to-End Scenarios & Live Parity (`M7.2-E`):**
   - Full CTest (`csharp: rules`, `ui-*`, `engine:*`, `editor_app:*`, `mcp:*`), Windows RenderDoc test verification (`X-4` attribution), live Avalonia window verification of **Scenarios A, B (`r42→r45` with real in-window authorization), C**, and refreshed Zero-SDK standalone launches (`RuinsAdventure` & `TimedRacing`, `VVL=0`).
