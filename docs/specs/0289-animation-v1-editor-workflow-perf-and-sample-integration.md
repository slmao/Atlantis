# Spec 0289: Animation V1 Editor Workflow, Native Perf & RuinsAdventure Integration

- **Status:** Approved
- **Author:** AI Agent (Batch 4 of Animation V1 audit remediation)
- **Created:** 2026-12-24
- **Related Plan(s):** [Plan 0289](../plans/0289-animation-v1-editor-workflow-perf-and-sample-integration.md)
- **Approval:** Human joint Spec+Plan sign-off, 2026-12-24 (authorizes implementation through verification and PR)
- **Related ADR(s):** None — preserves [ADR 0291](../adr/0291-gpu-vertex-skinning-and-animation-palette-architecture.md), [ADR 0313](../adr/0313-clip-preview-isolation-and-clip-metadata-coauthoring.md), [ADR 0314](../adr/0314-headless-animation-compiler-and-runtime-package-contract.md), [ADR 0319](../adr/0319-layered-masked-overlay-and-bone-socket-runtime-contract.md)

## Summary

Completes the final Animation V1 audit batch (`E03`, `T01`): wires real project animation clip discovery, live timeline/socket pose sampling, and verification-report debugging (`Debug` tab -> `PlaytestObserve`) in the Avalonia Animation Editor; eliminates per-frame heap reallocations and wasted unhit crowd-cache bakes in native `AnimationHost::prepareGpuPalette()`; replaces the empty `1 / 64 / 1K` CPU benchmark with active workloads; and integrates a real standalone compiled Animation V1 package into `RuinsAdventure` via a decoupled visual character child entity.

## Motivation / Problem Statement

1. **Editor workflow gap (`E03`):** `OpenAnimationEditorWindow()` opens a 1-second placeholder clip, never dispatches preview sample requests on timeline scrub, disables `Debug (A6)`, and exposes no UI to import CLI verification reports into `PlaytestObserve`.
2. **Native allocation & crowd-cache waste (`T01`):** `AnimationHost::prepareGpuPalette()` clears and reallocates `partSkinBindings_` and `scratchMeshCounts_` every frame (833 `operator new` / ~40 KB/frame for 64×13-part characters) and counts ineligible dynamic multi-part roots toward `kCrowdPoseCacheThreshold`, triggering unhit crowd-cache bakes. The A6 CPU benchmark leaves animators empty.
3. **Sample gap (`T01`):** `RuinsAdventureModule` still has no real Animation V1 runtime package wired to a visual character entity; existing A6 sample coverage used synthetic entities and hand-registered clips.

## Goals

- Discover real project `.animlib.json`, `.aanim`, `.animcontroller.json`, and `.clipmeta.json` assets in the Animation Editor, letting users pick real project clips and scrub live skeleton + socket/prop poses without placeholder-only lock-in.
- Enable the `Debug` tab to import CLI `AnimVerificationReport` JSON files (or run local verification), automatically jump to the first failing character/state/transition/tick in read-only `PlaytestObserve`, scrub recorded ticks, explain edges, and restore pre-observation selection/camera with untouched draft on exit.
- Achieve zero steady-state heap allocations in `AnimationHost::prepareGpuPalette()` for multi-part characters and prevent ineligible dynamic animators from triggering unhit crowd-cache bakes.
- Verify real active `1 hero / 64 mixed (13-part) / 1K crowd + 1 socketed hero` CPU workloads.
- Wire a committed standalone Animation V1 package (`anim_package.manifest.json` + `.animcompiled.json`) onto a decoupled visual child entity (`PlayerVisualEntity`) in `RuinsAdventure` covering `Idle`, `Move` (Blend1D), `Jump`, `Land`, gate-open celebration overlay, and save/load restoration while keeping `ExitGateEntity`'s single-writer transform logic intact.

## Non-Goals

- No new native C ABI entry points or `atlantis.remote/1` protocol changes.
- No NuGet dependencies in `src/csharp/`, `tests/csharp/`, or `examples/csharp/`.
- No Authoring assembly reference from `Atlantis.Engine` or `RuinsAdventure.GameLogic`.
- No Linux targets or Phase 2/3 rendering features.

## Requirements

### Functional

- **R1 (Editor Project Clip & Live Pose/Socket Sampling — `E03`):**
  - `AnimationEditorWorkspaceModel.LoadProjectAssets(projectRoot)` discovers `.animlib.json`, `.aanim`, and `.clipmeta.json`; `AnimationControllerWorkspaceModel.LoadProjectDirectory(projectRoot)` discovers `.animlib.json` and `.animcontroller.json`.
  - `OpenAnimationEditorWindow()` loads project animation assets when a project is open, opening the first real project clip/controller when available (falling back to placeholder only when none exist).
  - Scrubbing, stepping, playback, and bind-pose toggling automatically issue `AnimPreviewSampleEnvelope` and apply `AnimPreviewSampleResponse` (via pluggable provider or built-in `AnimationAssetPoseEvaluator` over loaded `.aanim` tracks + active controller sockets), updating joint positions and socket/preview-prop positions together on the preview canvas.
- **R2 (Editor Debug Tab & Report Import — `E03`):**
  - `Debug` tab is enabled in `AnimationEditorWindow` with "Import Report..." (file picker) and "Run Local Verify".
  - `AnimationControllerWorkspaceModel.ImportVerificationReport(report, cameraState)` enters read-only `PlaytestObserve`, pins the immutable observed snapshot, auto-jumps to the first `JumpTarget` (character, state, transition, tick), and exposes clickable characters/jump targets, a playtest tick slider, edge explanations, and Exit restoring selection/camera with unchanged draft revision/hash.
- **R3 (Native `prepareGpuPalette` Reuse & Crowd Eligibility — `T01`):**
  - Retain `partSkinBindings_` (generation-stamped) and `scratchMeshCounts_` (zeroed in place) across frames for 0 steady-state `operator new` inside `prepareGpuPalette()`.
  - Count only static-crowd-cache-eligible animators (excluding `characterRigs_` roots, `forceDynamicPath`, socketed entities, active blends, multi-sample or overlay pose-driven animators) when evaluating `kCrowdPoseCacheThreshold`.
- **R4 (Real `1 / 64 / 1K` CPU Workload Benchmarks — `T01`):**
  - `tests/runtime/animation_host_tests.cpp` exercises active `1 hero`, `64 × 13-part` (asserting 0 steady-state `prepareGpuPalette()` allocations and `crowdBakeCount() == 0`), and `1K crowd + 1 socketed hero` (asserting `crowdBakeCount() == 1`, `lastEvaluatedPoseCount() == 1`, and live socket movement).
- **R5 (`RuinsAdventure` Real Package Visual Integration — `T01`):**
  - Add `PlayerVisualEntity` (`parent=8`) to `examples/csharp/RuinsAdventure/assets/scenes/ruins_level.scene.txt` and `RuinsAdventureLevel.cs`, leaving `ExitGateEntity` single-writer logic untouched.
  - Commit a standalone runtime package under `examples/csharp/RuinsAdventure/assets/animations/` (`anim_package.manifest.json`, `ruins_hero.animcompiled.json`) loaded via `Atlantis.Engine.AnimationGraphLoader.LoadPackageBinding`.
  - Drive locomotion (`Idle`, `Move` Blend1D), `Jump`, `Land`, gate-open celebration overlay, and clean save/load restore in `RuinsAdventureModule`, backed by a real sample replay regression.

### Non-functional

- **Performance / Memory:** 0 steady-state heap allocations in `AnimationHost::prepareGpuPalette()` for 64×13-part characters; preserve 0 B/tick steady-state managed allocation in `AnimatorHost.Step`.
- **Portability:** Windows and Android Phase 1 constraints preserved; no new external dependencies.

## Proposed Design

- **Editor (`E03`):** Reuse existing `AnimationAssetPoseEvaluator` + `AnimPoseMath` inside `Atlantis.Editor.Model` to evaluate real `.aanim` tracks and socket FK transforms whenever a preview envelope is issued, while keeping `PreviewSampleProvider` injectable for runtime/test callers. Wire `AnimationEditorWindow`'s `Debug` tab directly to `AnimationControllerWorkspaceModel.ImportVerificationReport` / `JumpToReportTarget` / `ScrubPlaytestTick` / `ExitPlaytestObservation`.
- **Native (`T01`):** Add `partBindingGeneration_` to `AnimationHost` and `generation` to `PartSkinBindingEntry`; increment generation instead of clearing `partSkinBindings_`; zero `scratchMeshCounts_` values in place; gate crowd-cache counting with a shared `isCrowdCacheEligible(...)` helper.
- **Sample (`T01`):** `RuinsAdventureModule` optionally discovers `assets/animations` (or accepts `animationPackageDirectory` override), loads `LoadedAnimationPackageBinding`, attaches `AnimatorHost` to `PlayerVisualEntity`, and updates parameters from `_controller` velocity/grounded state and gate unlock events.

## Architectural Impact

None. Every module boundary (`Atlantis.Engine` isolated from Authoring, `RuinsAdventure.GameLogic` depending on `Atlantis.Engine` only, `Atlantis.Editor.Model` Avalonia-free), C ABI surface, and `atlantis.remote/1` protocol remains unchanged.

## Alternatives Considered

- **Add a new C ABI / remote RPC for Editor clip preview:** Rejected for V1 scope; `AnimationAssetPoseEvaluator` already evaluates identical `.aanim` + FK socket math deterministically offline and `PreviewSampleProvider` keeps live-runtime attachment pluggable without a protocol bump.
- **Animate `ExitGateEntity` via `AnimationHost` rigid clip in `RuinsAdventure`:** Rejected; violates single-writer transform ownership alongside existing deterministic `GateOpenProgress` logic.

## Testing & Verification Plan

- `Atlantis.Editor.Tests --repo` (adding `anim-e03` regressions: project clip discovery, live scrub moving hand bone + attached prop together, importing failing CLI `B01` report -> auto-jump to character/state/edge/tick -> exit restores selection/camera & draft untouched).
- `atlantis_runtime_tests.exe "[animation]"` (active `1 / 64 / 1K` benchmarks + 0-alloc `prepareGpuPalette` assertion + `crowdBakeCount == 0` for 64 multi-part characters).
- `ctest -R "AnimationHost"` & `ctest -R "RuntimeApplication A1\+A2"` (all Vulkan GPU tests + VVL clean).
- `ctest -R "csharp: (rules|anim-)"` + `Atlantis.Engine.Tests` (real `RuinsAdventureModule` replay covering move, jump, land, gate open, save/quit, continue/restore, and existing `RuinsAdventure` suites).
- `Atlantis.Mcp.Tests --anim-mcp` + Windows Editor smoke launch check (`Atlantis.Editor` build & headless/model verification).

## Risks & Open Questions

- Overriding `operator new` for scoped allocation counting in `atlantis_runtime_tests` must stay thread-local and overhead-free so unrelated tests are unaffected.
- `RuinsAdventure` existing replays (`full_clear`, `save_quit`, `continue`, `checkpoint_b_fall`) must keep byte-identical physics/crystal/gate behavior when `PlayerVisualEntity` is present.

## Out of Scope / Future Work

- Live out-of-process RPC preview streaming over `atlantis.remote/1` (future protocol extension).
- Real glTF/skinned mesh artwork replacement for `RuinsAdventure`'s block geometry.
