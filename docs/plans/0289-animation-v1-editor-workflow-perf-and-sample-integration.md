# Plan 0289: Animation V1 Editor Workflow, Native Perf & RuinsAdventure Integration

- **Spec:** [Spec 0289](../specs/0289-animation-v1-editor-workflow-perf-and-sample-integration.md)
- **Status:** Approved
- **Author:** AI Agent
- **Joint Human Review:** Approved by human, 2026-12-24 (authorizes implementation through verification and PR)

## Objective

Implement Batch 4 (`E03`, `T01`) of the Animation V1 audit remediation across the Avalonia Animation Editor, native `AnimationHost`, and `RuinsAdventure` sample, with full C++, Vulkan GPU, C#, Editor, and MCP verification.

## Milestones / Task Breakdown

1. **M1 — Editor Project Clip Discovery & Live Pose/Socket Preview (`E03`, Spec R1):**
   - Extend `AnimPreviewSampleResponse` with optional `SocketPoses`; add `LoadProjectAssets` and built-in `.aanim` + FK socket sampler (plus pluggable `PreviewSampleProvider`) to `AnimationEditorWorkspaceModel`, triggered on scrub/step/play/bind-pose/open.
   - Add `LoadProjectDirectory` to `AnimationControllerWorkspaceModel`; wire `MainWindow.ProjectWorkflow.cs` (`OpenAnimationEditorWindow`) to load project animation assets instead of placeholder-only defaults.
   - Add Project Clips picker, Load Library/Clip button, and live socket/prop visualization on `_previewCanvas` in `AnimationEditorWindow.cs`.
2. **M2 — Editor Debug Tab & Report Import (`E03`, Spec R2):**
   - Add `ImportVerificationReport` / `ImportVerificationReportFile` / `RunLocalVerification` to `AnimationControllerWorkspaceModel` (auto-entering `PlaytestObserve` and jumping to the first failing `JumpTarget`).
   - Enable `Debug` tab in `AnimationEditorWindow.cs` with report import file picker, local verify button, character & jump-target lists, playtest tick scrub slider, transition explanations, and Exit restore button.
3. **M3 — Native `prepareGpuPalette` Allocation & Crowd Eligibility (`T01`, Spec R3–R4):**
   - Add generation-stamped `PartSkinBindingEntry` reuse and in-place `scratchMeshCounts_` reset in `animation_host.h` / `animation_host.cpp`.
   - Restrict crowd-cache threshold counting via `isCrowdCacheEligible(...)` to exclude dynamic multi-part roots, socketed entities, blends, and multi-sample/overlay pose-driven animators.
   - Replace the empty `AnimationHost A6 R4` benchmark in `tests/runtime/animation_host_tests.cpp` with active `1 hero`, `64 × 13-part` (with scoped 0-alloc & 0-unhit-bake assertions), and `1K crowd + 1 socketed hero` workloads.
4. **M4 — `RuinsAdventure` Standalone Package & Visual Child Integration (`T01`, Spec R5):**
   - Add `PlayerVisualEntity` (`parent=8`) to `ruins_level.scene.txt` and `RuinsAdventureLevel.cs`.
   - Commit standalone runtime package under `examples/csharp/RuinsAdventure/assets/animations/` (`anim_package.manifest.json`, `ruins_hero.animcompiled.json`).
   - Wire `AnimationGraphLoader.LoadPackageBinding` + `AnimatorHost` in `RuinsAdventureModule.cs` for `Idle` / `Move` (Blend1D) / `Jump` / `Land` / gate-open `Celebrate` overlay and clean save/load restore while keeping `ExitGateEntity` single-writer logic untouched.
5. **M5 — Regression Tests & Full Matrix Verification:**
   - Add `anim-e03` regressions to `Atlantis.Editor.Tests/AnimationEditorTests.cs`.
   - Add real `RuinsAdventureModule` animation replay test (move, jump, land, gate open, save/quit, continue/load) to `tests/csharp/Atlantis.Animation.Tests/Program.cs` (and seed `PlayerVisualEntity` in `Atlantis.Engine.Tests` helper).
   - Run full C++, Vulkan GPU (VVL), C# rules/animation/engine, Editor, and MCP test suites; confirm clean `git diff --check` and open PR.

## Files / Modules Touched (expected)

- Docs:
  - `docs/specs/0289-animation-v1-editor-workflow-perf-and-sample-integration.md`
  - `docs/plans/0289-animation-v1-editor-workflow-perf-and-sample-integration.md`
- Editor (`E03`):
  - `src/editor_app/Atlantis.Editor.Model/AnimationEditor/AnimationEditorWorkspaceModel.cs`
  - `src/editor_app/Atlantis.Editor.Model/AnimationEditor/AnimationControllerWorkspaceModel.cs`
  - `src/editor_app/Atlantis.Editor/AnimationEditor/AnimationEditorWindow.cs`
  - `src/editor_app/Atlantis.Editor/MainWindow.ProjectWorkflow.cs`
  - `src/editor_app/tests/Atlantis.Editor.Tests/AnimationEditorTests.cs`
- Native Runtime (`T01`):
  - `src/runtime/include/atlantis/runtime/animation_host.h`
  - `src/runtime/src/animation_host.cpp`
  - `tests/runtime/animation_host_tests.cpp`
- Sample & Managed Tests (`T01`):
  - `examples/csharp/RuinsAdventure/assets/animations/anim_package.manifest.json`
  - `examples/csharp/RuinsAdventure/assets/animations/ruins_hero.animcompiled.json`
  - `examples/csharp/RuinsAdventure/assets/scenes/ruins_level.scene.txt`
  - `examples/csharp/RuinsAdventure/src/GameLogic/RuinsAdventureLevel.cs`
  - `examples/csharp/RuinsAdventure/src/GameLogic/RuinsAdventureModule.cs`
  - `tests/csharp/Atlantis.Animation.Tests/Program.cs`
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`

## Sequencing & Dependencies

M1 -> M2 (Editor preview & Debug tab share project asset discovery); M3 (native perf) and M4 (`RuinsAdventure`) are independent of M1–M2; M5 runs after M1–M4 complete.

## Verification Checklist

- [ ] Unit tests: `Atlantis.Editor.Tests --repo` (incl. `anim-e03`), `atlantis_runtime_tests.exe "[animation]"` (active `1 / 64 / 1K` + 0 steady-state allocs + 0 unhit bake), `ctest -R "csharp: (rules|anim-)"` (9/9)
- [ ] Headless integration tests: `Atlantis.Engine.Tests` (`animation-headless`, `anim-sm-async-assets`, `ruins-adventure` headless/save-load replays), `Atlantis.Mcp.Tests --anim-mcp`
- [ ] Image regression tests: N/A (no shader/lighting/render-pipeline visual changes)
- [ ] Vulkan Validation Layers clean: `ctest -R "AnimationHost"` (18/18 CPU+GPU) and `ctest -R "RuntimeApplication A1\+A2"` (Forward + Deferred)
- [ ] Other: `git diff --check` clean; zero NuGet / zero Authoring ref in `Atlantis.Engine` and `RuinsAdventure.GameLogic`

## Rollback Plan

Revert the Batch 4 PR commit cleanly via `git revert`; no persistent binary schema or C ABI changes are introduced.

## Definition of Done

Per [docs/process/definition-of-done.md](../process/definition-of-done.md), no deltas.
