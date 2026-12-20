# Plan 0252: UI-M7.1 Security Hardening, Component Part Editing & Runtime Zero-Alloc Parity

- **Spec:** [Spec 0252](../specs/0252-ui-m71-hardening-part-editing-and-zero-alloc.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-20 (approved Spec 0252 + Plan 0252 for implementation, verification, and PR; renumbered from 0251 on rebase onto `origin/main` `aae195af`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Execute the M7.1 hardening batches (`M7.1-A`, `M7.1-C`, `M7.1-B`, `M7.1-D`) on a single candidate branch with zero C++, shader, C ABI, or NuGet changes, closing all 10 verified defects (`A1–A3`, `B1–B2`, `C1–C5`) and remaining desktop/Vulkan acceptance evidence.

## Tasks & Sequencing

1. **Batch A — Session Authorization & Protected-Node Invariants (P0):**
   - Fix `UiEditScope` (`null` = unrestricted, empty = deny all, subtree-aware dual `Caller` + `Ceiling` check) and default `UiSessionPolicy` to `(AllowAiDraftWrites: false, AllowAiDiskSave: false)` in `UiLocksAndScope.cs`; wire explicit `--ui-allow-writes` / `--ui-allow-save` flags in `Atlantis.Mcp/Program.cs` & `UiToolRegistry.cs`.
   - Extract shared `UiPreviewDiffEngine.ValidateProtectedNodes` covering indirect layout shifts (`A2`) and interactive hit-interception (`A3`, distinguishing interactive controls from non-interactive decorations) and enforce it in `UiAuthoringSession` (`Commit`, `Undo`, `Redo`) and `UiAutoRepairEngine`.
   - Add `Scope` (canonicalized) to `UiAuthoringProtocol.SerializeCommitRequestPayload` and `SafeArea` + write flags to `UiAuthoringSession.ComputeAutoRepairHash` (`C4`).
2. **Batch C — Runtime Core & Zero-Alloc Engine Fixes (P1):**
   - Fix `UiVirtualList.SetItemCount` container scroll sync, pool-row capture cancellation in `UiInputRouter`, and logical-index focus tracking (`C1`).
   - Add `UiBindableProperties` single source of truth shared by `UiDocumentValidator` and `UiBindingEvaluator`; implement `Button.disabled` (calling `UiInstance.SetDisabled`) and `opacity` bindings while rejecting unsupported bindings across commit/check/build/publish (`C2`).
   - Replace per-glyph string key allocation in `UiAssetTextureResolver.ResolveFontPage` with a zero-alloc value-type cache key (`C5`).
3. **Batch B — Editor Part Editing, Slot/Component Authoring & Atomic Catalog Switch (P0 + C3):**
   - Add `UiComponentResolver.TryResolveExpandedPart` in `Atlantis.Ui.Core`; wire `instance/part` target resolution through `UiInspectorProjection`, `UiDragSnapController`, `UiEditorWorkspaceModel`, `UiCanvasControl`, `UiHierarchyPalettePanel`, and `UiInspectorPanel` (`B1`).
   - Make `UiEditorWorkspaceModel.OpenFile` / `LoadProjectCatalog` transactional so malformed target catalogs leave the previous workspace intact (`C3`).
   - Add `GetAvailableSlots`, `ExtractSelectionToComponent`, `SetDocumentTheme`, `ImportAssetFile`, and `SetPreviewControllerPage` in `UiEditorWorkspaceModel`, and expose compact slot targeting, `+ Component`, theme/asset/state controls in `UiHierarchyPalettePanel` / `UiEditorWindow` (`B2`).
4. **Batch D — Tests, Live Parity & Release Verification:**
   - Add regression tests across `Atlantis.Ui.Tests`, `Atlantis.Engine.Tests` (including Release `0 B` C5 measurement), `Atlantis.Editor.Tests`, and `Atlantis.Mcp.Tests`.
   - Run full CTest (`csharp: rules`, `ui:*`, `engine:*`, `mcp:*`, `editor_app:*`), `--ui-smoke`, live Avalonia mouse-drag `race/timer` capture, Avalonia vs. Windows Vulkan (`VVL=0`) parity captures, and Zero-SDK standalone verification; open PR.

## Files Touched

- **Core (`Atlantis.Ui.Core`):**
  - `src/csharp/Atlantis.Ui.Core/Bindings/UiBindableProperties.cs` (new)
  - `src/csharp/Atlantis.Ui.Core/Bindings/UiBindingEvaluator.cs`
  - `src/csharp/Atlantis.Ui.Core/UiDocumentValidator.cs`
  - `src/csharp/Atlantis.Ui.Core/Components/UiComponentResolver.cs`
  - `src/csharp/Atlantis.Ui.Core/Layout/UiVirtualList.cs`
  - `src/csharp/Atlantis.Ui.Core/Runtime/UiInputRouter.cs`
  - `src/csharp/Atlantis.Ui.Core/Runtime/UiInstance.cs`
- **Authoring (`Atlantis.Ui.Authoring`) & MCP (`Atlantis.Mcp`):**
  - `src/csharp/Atlantis.Ui.Authoring/UiLocksAndScope.cs`
  - `src/csharp/Atlantis.Ui.Authoring/UiAuthoringProtocol.cs`
  - `src/csharp/Atlantis.Ui.Authoring/UiAuthoringSession.cs`
  - `src/csharp/Atlantis.Ui.Authoring/UiPreviewDiffEngine.cs`
  - `src/csharp/Atlantis.Ui.Authoring/UiAutoRepairEngine.cs`
  - `src/mcp/Atlantis.Mcp/Program.cs`
  - `src/mcp/Atlantis.Mcp/UiToolRegistry.cs`
- **Engine (`Atlantis.Engine`):**
  - `src/csharp/Atlantis.Engine/UiAssetTextureResolver.cs`
- **Editor (`Atlantis.Editor.Model` & `Atlantis.Editor`):**
  - `src/editor_app/Atlantis.Editor.Model/UiEditor/UiInspectorProjection.cs`
  - `src/editor_app/Atlantis.Editor.Model/UiEditor/UiDragSnapController.cs`
  - `src/editor_app/Atlantis.Editor.Model/UiEditor/UiEditorWorkspaceModel.cs`
  - `src/editor_app/Atlantis.Editor/UiEditor/UiCanvasControl.cs`
  - `src/editor_app/Atlantis.Editor/UiEditor/UiHierarchyPalettePanel.cs`
  - `src/editor_app/Atlantis.Editor/UiEditor/UiInspectorPanel.cs`
  - `src/editor_app/Atlantis.Editor/UiEditor/UiEditorWindow.cs`
- **Tests & Docs:**
  - `tests/csharp/Atlantis.Ui.Tests/UiM71HardeningTests.cs` (new), plus existing UI/Engine/MCP/Editor test files updated only where `UiSessionPolicy` defaults now require explicit write opt-in
  - `tests/csharp/Atlantis.Engine.Tests/UiRuntimeIntegrationTests.cs`
  - `src/mcp/tests/Atlantis.Mcp.Tests/UiMcpTests.cs`
  - `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`
  - `docs/specs/0252-ui-m71-hardening-part-editing-and-zero-alloc.md`, `docs/plans/0252-ui-m71-hardening-part-editing-and-zero-alloc.md`, `docs/specs/README.md`

## Verification Checklist

- [x] **A1–A3 & C4:** Disjoint scope blocked, parent-child scope allowed, standalone MCP preview-only by default (`--ui-allow-writes`/`--ui-allow-save` opt-in), indirect locked-node shift blocked across commit/repair/undo/redo, interactive occluder blocked vs. non-interactive decoration allowed, changed scope/safe-area returns `RequestIdConflict` (`csharp: ui-m7-stability`, `mcp: ui authoring tools` — PASS).
- [x] **B1–B2 & C3:** Canvas click/drag on `race/timer` selects & updates Inspector and commits one instance override (`r1 → r2`, `inset: [590, 30]` via real Windows OS pointer input in Avalonia) without editing `RaceHUD.ui_component.json`; slot-targeted `Counter@1.0.0` insert, `ExtractSelectionToComponent`, theme/controller switch, and atomic rollback on malformed catalog all pass (`editor_app: camera convention` / `UiEditorTests` — PASS).
- [x] **C1–C2 & C5:** Virtual list scroll-release/focus-key/shrink sync passes; `Button.disabled` + `opacity` bindings work while unsupported bindings fail commit/check/build/publish; Release `UiAssetTextureResolver` steady-state rebuild allocates `0 B` over 1,000 forced iterations (`Atlantis.Engine.Tests [ui-m7-runtime]` Release — PASS).
- [x] **Full Suite & Live Parity:** `28/28` CTest (`csharp: rules`, 9 `csharp: ui-*`, 6 headless + 3 live Vulkan `VVL=0` `csharp: engine`, 5 `editor_app:*`, 4 `mcp:*`), `Atlantis.Editor --ui-smoke` (`exit=0`), real Avalonia pointer-drag capture (`rev=2`), Avalonia vs. Windows Vulkan (`VVL=0`) parity check, Zero-SDK standalone `RuinsAdventure` & `TimedRacing` (`ExitCode=0`, `VVL=0`, 0 Authoring/CLI/MCP DLLs), and `atlantis_runtime --gate --applies` (`applies: false`) all pass.

## Rollback & Definition of Done

Revert the PR commit(s); zero C++, shader, C ABI, or NuGet changes. See [definition-of-done.md](../process/definition-of-done.md).
