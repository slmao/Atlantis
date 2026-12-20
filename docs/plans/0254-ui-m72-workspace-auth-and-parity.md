# Plan 0254: UI-M7.2 Multi-Document Draft Isolation, In-Editor AI Authorization & Interaction Parity

- **Spec:** [Spec 0254](../specs/0254-ui-m72-workspace-auth-and-parity.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-20 (approved Spec 0254 + Plan 0254 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Execute all 5 M7.2 batches (`M7.2-A` through `M7.2-E`) on branch `feat/0254-ui-m72-workspace-auth-and-parity` with zero C++, shader, C ABI, or NuGet changes, closing all 9 verified audit items (`72-P0-01`–`72-P0-04`, `72-P1-01`–`72-P1-05`) and remaining end-to-end exit evidence (`Scenarios A–C`, `X-1`–`X-4`).

## Tasks & Sequencing

1. **Batch A — Multi-Document Workspace & Draft Protection (`72-P0-01`):**
   - Add per-document state preservation in `UiAuthoringSession` (`OpenOrActivateFile`, `HasExternalDiskChange`, `CloseDocument`, unique `NewDocument` IDs) and per-tab metadata (`UiWorkspaceTabState`: `ProjectKey`, `DocumentId`, `BackingPath`, `LastSavedRevision`, `LastSavedSha256`, `SelectedNodeId`) in `UiEditorWorkspaceModel`.
   - Update `UiEditorWindow` tab switching to activate in-memory tabs without reloading disk, show per-tab dirty/rev indicators, prompt Save/Discard/Cancel when closing dirty tabs, and surface external file diffs before reload.
2. **Batch B — In-Editor AI Authorization & MCP Context (`72-P0-02`):**
   - Extend `UiSessionPolicy` (`AuthorizedProjectRoot`, `AuthorizedDocumentId`, `AllowedOperations`) and enforce document/project/op matching in `UiAuthoringSession` (`TryProposeClone`, `Commit`, `Undo`, `Redo`, `Save`) and `UiAutoRepairEngine`.
   - Expose `SetAiAuthorization` / `RevokeAiAuthorization` / live policy summary in `UiEditorWorkspaceModel` and an interactive authorization popover on `UiEditorWindow`'s loopback pill (shared by `--ui` and `MainWindow` `--project`).
   - Enrich `UiAuthoringServer.HandleDescribe` (`ui.describe`) with `activeDocument`, `selectedNodeId`, effective `policy`, component `requiredBindings` metadata, and active document instance slots.
3. **Batch C — Component Binding Selection, Atomic Font Import & Menu State UI (`72-P0-03`, `72-P1-01`, Scenario A):**
   - Add `GetRequiredBindingCandidates` in `UiEditorWorkspaceModel`; stop silently picking the alphabetically first port when ambiguous; add compact binding-picker dialog in `UiHierarchyPalettePanel` (Cancel leaves zero nodes).
   - Make `ImportAssetFile` transactional for `.afont.json` + all referenced `pages[]` PNGs + `ui_catalog.json` with full rollback on missing pages or invalid reload; flag raw `.ttf`/`.otf` as requiring `atlantis_font_baker`.
   - Add minimal controller (`SetControllerDefinition` / `RemoveController`) and `textKey`/`labelKey` editing controls in `UiEditorWorkspaceModel` + `UiInspectorPanel` / `UiEditorWindow` for Scenario A bilingual `saveState` menus.
4. **Batch D — Exact 2D Occlusion Guard, Runtime Core & Same-Tx Auto-Repair (`72-P0-04`, `72-P1-02`–`72-P1-05`):**
   - Replace 5-point sampling in `UiPreviewDiffEngine.TryDetectHitOcclusion` with exact 2D clipped-rect partition hit-testing (`72-P0-04`).
   - Decouple static `textKey`/`labelKey` localization from non-text bindings in `UiBindingEvaluator` (`72-P1-02`).
   - Fix `UiVirtualList` explicit `FocusIndex` vs. scroll restore and shrink focus clearing (`72-P1-03`), plus `UiInputRouter` / `UiVirtualList` business-key capture tracking and same-index key-swap cancellation (`72-P1-04`).
   - Upgrade `UiAutoRepairEngine.TryAppendLayoutRepairs` to inspect the candidate projected tree, map newly inserted overflowing `Text` back to `Insert` ops (and exposed component parts to overrides), and return structured diagnostics when repair cannot proceed (`72-P1-05`).
5. **Batch E — Regression Suites, Real GPU 200-Reload & E2E Acceptance (`M7.2-E`):**
   - Add unit/integration coverage in `Atlantis.Ui.Tests`, `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`, and real Vulkan GPU 200-reload/destroy test (`X-2`) in `Atlantis.Engine.Tests`.
   - Execute full CTest gate, Release `0 B` check, Windows RenderDoc probe attribution (`X-4`), real Avalonia window verification for Scenarios A/B/C, and refreshed Zero-SDK standalone launches; open PR.

## Files Touched

- **Core (`Atlantis.Ui.Core`):**
  - `src/csharp/Atlantis.Ui.Core/Bindings/UiBindingEvaluator.cs`
  - `src/csharp/Atlantis.Ui.Core/Layout/UiVirtualList.cs`
  - `src/csharp/Atlantis.Ui.Core/Runtime/UiInputRouter.cs`
  - `src/csharp/Atlantis.Ui.Core/Runtime/UiInstance.cs`
- **Authoring (`Atlantis.Ui.Authoring`):**
  - `src/csharp/Atlantis.Ui.Authoring/UiLocksAndScope.cs`
  - `src/csharp/Atlantis.Ui.Authoring/UiAuthoringProtocol.cs`
  - `src/csharp/Atlantis.Ui.Authoring/UiAuthoringSession.cs`
  - `src/csharp/Atlantis.Ui.Authoring/UiAuthoringServer.cs`
  - `src/csharp/Atlantis.Ui.Authoring/UiPreviewDiffEngine.cs`
  - `src/csharp/Atlantis.Ui.Authoring/UiAutoRepairEngine.cs`
- **Editor (`Atlantis.Editor.Model` & `Atlantis.Editor`):**
  - `src/editor_app/Atlantis.Editor.Model/UiEditor/UiEditorWorkspaceModel.cs`
  - `src/editor_app/Atlantis.Editor.Model/UiEditor/UiInspectorProjection.cs`
  - `src/editor_app/Atlantis.Editor/UiEditor/UiEditorWindow.cs`
  - `src/editor_app/Atlantis.Editor/UiEditor/UiHierarchyPalettePanel.cs`
  - `src/editor_app/Atlantis.Editor/UiEditor/UiInspectorPanel.cs`
  - `src/editor_app/Atlantis.Editor/MainWindow.ProjectWorkflow.cs`
- **Tests & Docs:**
  - `tests/csharp/Atlantis.Ui.Tests/UiM72HardeningTests.cs` (new) + `M7ProductionStabilityTests.cs`
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs` (real Vulkan GPU 200-reload `X-2` check)
  - `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`
  - `src/mcp/tests/Atlantis.Mcp.Tests/UiMcpTests.cs`
  - `docs/specs/0254-ui-m72-workspace-auth-and-parity.md`, `docs/plans/0254-ui-m72-workspace-auth-and-parity.md`, `docs/specs/README.md`

## Verification Checklist

- [x] **M7.2-A (`72-P0-01`):** Verified by `UiM72HardeningTests` (`csharp: ui-m7-stability`) and `UiEditorTests` (`editor_app: camera convention`): tab switching preserves `r2` draft, selection (`race/timer`), moved rect, and 1-item history; Undo affects active tab only; repeated `NewDocument` allocates unique IDs (`untitled-ui`, `untitled-ui-2`); dirty close refuses without `forceDiscard`; external disk SHA change detected cleanly.
- [x] **M7.2-B (`72-P0-02`):** Verified by `UiM72HardeningTests`, `UiEditorTests`, `UiMcpTests` (`mcp: ui authoring tools`), and live `Atlantis.Editor --ui race_hud.ui.json --ui-smoke --ui-listen` (`exit=0`): in-editor authorization (`Preview-Only` / `Selected Target` / `Current Document` + separate `Allow AI Disk Save`) projects live in `ui.describe`; switching docs does not transfer grant; revocation blocks subsequent commits immediately.
- [x] **M7.2-C (`72-P0-03`, `72-P1-01`, Scenario A):** Verified by `UiEditorTests` (`editor_app: camera convention`): ambiguous `Counter@1.0.0` binding refuses silent auto-pick (`MissingBinding`, 0 nodes) and commits cleanly with explicit `race.remainingGates` (`REMAINING 2` / `剩余 2`); `.afont.json` import stages all PNG pages and rolls back atomically on missing page (raw `.ttf` rejected with `atlantis_font_baker` guidance); bilingual `saveState` (`noSave`/`hasSave`) menu authored via workspace APIs without manual JSON edits.
- [x] **M7.2-D (`72-P0-04`, `72-P1-02`–`72-P1-05`):** Verified by `UiM72HardeningTests` (`csharp: ui-m7-stability`) & `UiMcpTests` (`mcp: ui authoring tools`): exact 2D partition guard rejects `26×38` strip & transparent interactable cover over locked `pause` while allowing non-interactive decoration; `Button.disabled` preserves `zh-CN`/`en` labels (`继续存档`/`CONTINUE`); consecutive `FocusIndex(500→499)` activates `k499` & shrink clears focus/scroll; same-index key swap cancels mouse/touch capture; same-tx newly inserted overflowing `Text` without `ref` and exposed component parts auto-repair cleanly within budget.
- [x] **M7.2-E (Full Gate & Live Parity):** Verified: `26/26` UI/C#/Editor/MCP-UI/Vulkan-UI CTest suites passed (`csharp: rules`, `9/9 csharp: ui-*`, `7/7 csharp: engine` including `live-ui-batches` real Vulkan GPU 200-reload `X-2` `VVL=0` in `1.12s`, `5/5 editor_app:*` with `camera convention: 1545 checks passed, 0 failed` including Windows RenderDoc tests for `X-4`, `4/4` UI/policy/mapping `mcp:*`), Release `ui-m7-runtime` `0 B` PASS, `--gate --applies` `{"applies":false,"matched":[]}`, live Avalonia `--ui-smoke` (`exit=0`), and Zero-SDK `RuinsAdventure` & `TimedRacing` 30-frame launches (`exit=0`, `VVL=0`). Note: `mcp: live integration on integrated_showcase_demo` fails on `assets.preview_mesh` (`src/runtime/src/mesh_preview.cpp:234` `shader inputs failed`) due to a pre-existing base bug on `origin/main` (`55d4c4d7`/`3372e2cd`) outside this C#-only PR's scope.

## Rollback & Definition of Done

Revert the PR commit(s); zero C++, shader, C ABI, or NuGet changes. See [definition-of-done.md](../process/definition-of-done.md).
