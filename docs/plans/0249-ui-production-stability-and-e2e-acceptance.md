# Plan 0249: UI Production Stability, Validation Parity & End-to-End Acceptance (UI-M7)

- **Spec:** [Spec 0249](../specs/0249-ui-production-stability-and-e2e-acceptance.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-20 (approved Spec 0249 + Plan 0249 + ADR 0290 for UI-M7 implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Execute [Spec 0249](../specs/0249-ui-production-stability-and-e2e-acceptance.md) cleanly in two ordered implementation waves (`M7-1` core runtime/validation/fonts, `M7-2` concurrency/editor/MCP/CLI/E2E acceptance) inside isolated worktree `D:\Atlantis-UI-M7`, preserving all existing assembly boundaries and zero-NuGet rules.

## Milestones

1. **M7-1A — OFL `.afont` Atlases & Runtime `UiAssetTextureResolver` (`P0-01`):**
   - Bake redistributable SIL OFL 1.1 Latin+CJK `.afont.json` + RGBA8 PNG pages (+ `OFL-1.1.txt`) into `examples/csharp/RuinsAdventure/assets/ui/fonts/` and `examples/csharp/TimedRacing/assets/ui/fonts/`.
   - Add pure-managed zero-NuGet `UiPngDecoder` + `UiAssetTextureResolver` in `Atlantis.Engine` (versioned handle caching + deterministic release on dispose/reload), wire both sample modules, and verify live Vulkan glyph rendering & 200-reload zero-leak stability.
2. **M7-1B — Unified Expanded Validation, `RaceHUD` Fix & Input/Scroll Unification (`P0-03`, `P1-03`, `P1-06`, `P1-07`, `P1-08`):**
   - Add `UiDocumentValidator` in `Atlantis.Ui.Core` (strict component/part/binding/type/action/expanded-parent constraint checks; remove unknown-part root fallback in `UiComponentResolver`), wire into `UiAuthoringSession`, `UiPreviewDiffEngine`, `UiAutoRepairEngine`, and `UiProjectPackager`.
   - Move `RaceHUD@1.2.0` `timer` out of `Stack` into free-positioned `raceRoot` layer with clearance beside `pause`.
   - Fix `UiInstance.SetDisabled` immediate capture/focus cleanup and unify `UiInputAdapter.WheelDelta` + `UiInputRouter` (wheel + touch drag) + `UiVirtualList` shared scroll state.
3. **M7-2A — Async Notification Safety, Drag OCC, Lock/Undo/Grant Hardening & CLI CAS (`P0-02`, `P1-01`, `P1-02`, `P2-01`):**
   - Isolate `UiAuthoringServer.DocumentChanged` from request `try/catch` and marshal Avalonia workspace refreshes to `Dispatcher.UIThread` with monotonic revision guard.
   - Bind `UiDragSnapController` to drag-start `BaseRevision` OCC; enforce descendant locks, undo/redo conflict detection, AI-only default undo, and `UiSessionPolicy` preview-by-default authorization ceiling across `UiAuthoringSession` and `Atlantis.Mcp`.
   - Prioritize `(docId, requestId, payloadHash)` lookup before revision checks across all mutating commands; add `--file-digest` CAS and session-only guards in `Atlantis.Ui.Cli`.
4. **M7-2B — Shared Catalog Discovery, Textured Avalonia Canvas & Scenarios A/B/C Acceptance (`P1-04`, `P1-05`, `R10`):**
   - Add `UiProjectDiscovery` in `Atlantis.Ui.Core` and auto-load `ui_catalog.json` in `Atlantis.Editor` (`--ui` & `MainWindow`), `Atlantis.Ui.Cli`, and `Atlantis.Mcp`.
   - Render real `.afont`/image PNG atlases in `UiCanvasControl` from `UiBatchFrame` UVs/clips/tints and remove duplicate `DrawRuntimeTexts`.
   - Add automated regressions for all 12 items + Scenarios A, B, C; run Windows Vulkan `VVL=0`, zero-SDK publish, MCP stdio, and `ctest` gates; sync docs (`docs/specs/README.md`, `docs/architecture/module_boundaries.md`).

## Files Touched (expected)

- `src/csharp/Atlantis.Ui.Core/`: `UiDocumentValidator.cs` (new), `UiProjectDiscovery.cs` (new), `Components/UiComponentResolver.cs`, `UiWidgetCatalog.cs`, `Layout/UiLayoutEngine.cs`, `Layout/UiVirtualList.cs`, `Runtime/UiInputRouter.cs`, `Runtime/UiInstance.cs`
- `src/csharp/Atlantis.Ui.Authoring/`: `UiAuthoringSession.cs`, `UiAuthoringServer.cs`, `UiAuthoringProtocol.cs`, `UiLocksAndScope.cs`, `UiUndoHistory.cs`, `UiPreviewDiffEngine.cs`, `UiAutoRepairEngine.cs`
- `src/csharp/Atlantis.Ui.Cli/`: `Program.cs`, `UiProjectPackager.cs`
- `src/csharp/Atlantis.Engine/`: `UiRuntimeHost.cs`, `UiAssetTextureResolver.cs` (new)
- `src/editor_app/Atlantis.Editor.Model/UiEditor/`: `UiDragSnapController.cs`, `UiEditorWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/`: `Program.cs`, `MainWindow.ProjectWorkflow.cs`, `UiEditor/UiEditorWindow.cs`, `UiEditor/UiCanvasControl.cs`, `UiEditor/UiBottomDrawerPanel.cs`, `UiEditor/UiHierarchyPalettePanel.cs`, `UiEditor/UiInspectorPanel.cs`
- `src/mcp/Atlantis.Mcp/`: `Program.cs`, `UiToolRegistry.cs`
- `examples/csharp/RuinsAdventure/`: `src/GameLogic/RuinsAdventureModule.cs`, `assets/ui/ui_catalog.json`, `assets/ui/fonts/` (new OFL `.afont.json`, `_page0.png`, `OFL-1.1.txt`)
- `examples/csharp/TimedRacing/`: `src/GameLogic/TimedRacingModule.cs`, `assets/ui/ui_catalog.json`, `assets/ui/components/RaceHUD.ui_component.json`, `assets/ui/fonts/` (new OFL `.afont.json`, `_page0.png`, `OFL-1.1.txt`)
- Tests: `tests/csharp/Atlantis.Ui.Tests/`, `tests/csharp/Atlantis.Engine.Tests/`, `src/editor_app/tests/Atlantis.Editor.Tests/`, `src/mcp/tests/Atlantis.Mcp.Tests/`, `tests/tools/`
- Docs: `docs/specs/README.md`, `docs/architecture/module_boundaries.md`

Zero changes to C++ runtime/renderer/RHI, `shaders/`, C ABI headers, `allowed_packages.txt`, or `Directory.Packages.props`.

## Sequencing

M7-1A → M7-1B → M7-2A → M7-2B.

## Verification Checklist

- [x] `P0-01`: Live Vulkan captures of `RuinsAdventure` & `TimedRacing` (including zero-SDK published executables) verified crisp SIL OFL 1.1 Noto Sans SC EN/zh-CN `.afont` glyphs (`TextureHandle > 0`, `MissingGlyph = 0`), plus 200-reload zero-texture-leak test (`csharp: engine ui-m7-runtime`).
- [x] `P0-02`: Loopback commit with real live Avalonia `UiEditorWindow` (`--ui --ui-listen`) and injected panel fault test (`UiEditorTests` + `M7ProductionStabilityTests`) returned `ok=true` `r2` + cached replay without converting into `InvalidRequest`.
- [x] `P0-03` & `P1-08`: Missing component, unknown part (`timerr.seconds`), and type-mismatched binding (`gates.value <- race.bestLine`) rejected identically across commit, preview, auto-repair, `check-project`, and `build-package` (`M7ProductionStabilityTests`; zero writes; previous good package preserved).
- [x] `P1-01`: Dragging across concurrent AI edit returns `StaleRevision` without overwriting `(400, 200)` or polluting undo history (`editor_app: camera convention` 1491/1491).
- [x] `P1-02`: Locked descendant blocks parent delete/move; redo conflict preserves human `0.75`; AI undo restricted to AI tx by default; unauthorized `ValidateAndRepair` defaults to preview-only with zero writes (`M7ProductionStabilityTests` + `mcp: ui authoring tools` 36/36).
- [x] `P1-03`: `RaceHUD` `timer` moves to top-right without overlapping `pause` (`r43` screen rect changes; `r44`/`r45` preserve it, visually confirmed on live Avalonia window); `Stack`-controlled part override returns `LayoutControlledProperty`.
- [x] `P1-04` & `P1-05`: Cold-starting `--ui race_hud.ui.json` (no `--project`) auto-loads `ui_catalog.json` with zero `MissingComponent`; `UiCanvasControl` renders HighQuality textured `.afont` atlas matching live Vulkan layout/wrap with zero solid glyph blocks.
- [x] `P1-06` & `P1-07`: `SetDisabled(true)` clears focus/captures (`0` actions); `UiInputAdapter.WheelDelta` + touch/keyboard/programmatic scroll on 1,000-row `UiVirtualList` stay synchronized (`120px` -> index `0 → 3`, focus `500`, `0 B/frame`).
- [x] `P2-01`: Persistent session request-hash idempotency across commit/undo/redo/validateAndRepair; CLI `--file-digest` CAS prevents duplicate button creation; local file mode refuses session-only `undo`/`redo`/`lock` with `SessionRequired`.
- [x] **Scenarios A, B, C + T01–T10:** All three E2E paths verified (`ctest` 33/33 headless/policy/`project_cli`, 3/3 live Windows Vulkan `VVL=0` `live-ui-batches`/`ruins-adventure-live`/`timed-racing-live`, `editor_app` 1491/1491 + `--ui-smoke`, `mcp` 36/36 UI + 2833/2833 3D, and zero-SDK standalone Windows publish of both samples with `ATLANTIS_SDK_ROOT` unset and 0 Authoring/CLI/MCP DLLs).

## Rollback & Definition of Done

Revert the M7 PR commit(s) if needed; zero C++/C ABI/shader schema changes. See [definition-of-done.md](../process/definition-of-done.md).
