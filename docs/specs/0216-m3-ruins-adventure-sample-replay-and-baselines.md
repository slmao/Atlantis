# Spec 0216: Complete `Ruins Adventure` Sample, Local Replay Gate & Performance Baselines (M3-4)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0216](../plans/0216-m3-ruins-adventure-sample-replay-and-baselines.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0249](../adr/0249-component-source-generator-and-deterministic-physics-boundary.md), [ADR 0254](../adr/0254-hud-rendergraph-overlay-and-xaudio2-audio-host.md), [ADR 0256](../adr/0256-runtime-scene-switching-and-versioned-save-store.md), [ADR 0257](../adr/0257-ruins-adventure-sample-local-replay-gate-and-additive-game-timing.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **M3-4** (M3 capstone) as a standalone vertical-slice sample game **Ruins Adventure** exercising `Atlantis.Engine`'s public APIs end-to-end, backed by a local CTest replay gate and report-only Release timing baselines — with **zero native engine changes**, **zero new dependencies**, and **zero CI workflow additions**:
1. **Standalone `Ruins Adventure` Sample (`R1`):** Add `examples/csharp/RuinsAdventure/` (two catalog scenes, 10 crystals, checkpoints, exit gate tween, Title/Pause/Victory menus, HUD, save/continue, clean restart, and three self-synthesized CC0 `.wav` assets). Leave `examples/csharp/RuinsPrototype/` untouched.
2. **Committed Replays & Local CTest Replay Gate (`R2`):** Commit three deterministic `.atlantis-replay.jsonl` scripts (`full_clear`, `save_quit`, `continue`) and verify them via two CTest suites: `ruins-adventure-headless` (`ReplayRunner` + shared `MemorySaveStore`) and `ruins-adventure-live` (live Vulkan `GameHost.Run`, `VVL_HITS=0`).
3. **Additive `atlantis.game_timing/1` Fields & Report-Only Baseline (`R3`):** Extend `FrameTimingSummary` with allocation-free init-only fields (`startupMs`, `frameP50Ms`, `frameP95Ms`, `frameP99Ms`, `frameMaxMs`, `peakWorkingSetBytes`) and commit a report-only median-of-3 Release baseline under `examples/csharp/RuinsAdventure/baselines/`.
4. **Relocated-SDK & Zero-SDK Published Package E2E (`R4`):** Verify `atlantis_project test --replay`, `publish --config Release`, SDK deletion, and standalone execution of `full_clear` plus `save_quit` → `continue` with `--save-dir` (`VVL_HITS=0`).

## Problem & Goals

- M1–M3-3 landed project packaging, physics/components, HUD/menus/audio, and save/load/scene switching individually, but no complete playable sample ties Title → Level → Pause/Save&Quit → Continue → Victory → Play Again together and measures startup, frame-time tail, and peak memory.
- Without committed replay scripts verified by CTest, regressions in the end-to-end game loop could go unnoticed.

**Goals:** Ship an offline-playable, source-available vertical-slice sample built solely on public `Atlantis.Engine` APIs, reproducible deterministically across headless, live Vulkan, and standalone published packages, with recorded baseline timing metrics.

## Non-Goals

- No glTF/skeletal-skinned assets in this sample (skinning remains covered by Spec 0211 tests; mechanism animation uses a deterministic C# transform tween).
- No GitHub Actions or CI pipeline YAML (no CI pipeline exists; `docs/process/ci-strategy.md` requires a dedicated CI spec).
- No changes to `atlantis_runtime --gate`, `tests/performance/baselines/`, or `profile.json`, and no Android/iOS sample packaging.
- Zero changes to `src/rhi/`, `src/vulkan_backend/`, `src/render_graph/`, `src/renderer/`, `src/asset_system/`, `src/world/`, `src/connection/`, `src/remote/`, `src/authoring/`, `src/editor_app/`, `src/runtime/` (including `capi/`), `src/tools/`, `shaders/`, `templates/`, `examples/csharp/RuinsPrototype/`, or `.github/`.

## Requirements

- **R1 — `examples/csharp/RuinsAdventure/` Sample Project (`RuinsAdventure.GameLogic`):**
  - **Scenes (GUID prefix `21600000-0000-4000-8000-…`):** Two catalog scenes — `title.scene.txt` (backdrop + camera; entry scene) and `ruins_level.scene.txt` (linear side-scrolling level along `+X`: start platform + checkpoint A, broken-bridge gap requiring a jump, crystal platforms, hazard pit + checkpoint B, exit gate). Includes 10 crystals, player, exit gate, checkpoint pads, directional light, and camera.
  - **Assets & Physics:** Text-authored meshes only (copy `block.mesh.txt` from `RuinsPrototype`, scaled blocks for geometry). Collision and triggers defined in C# via existing `PhysicsWorld`, `CharacterController`, and `TriggerVolume` (matching `RuinsGameModule`).
  - **Game Flow:** Title `MenuScreen` (`Start`, `Continue` shown only if save exists, `Quit`) → level; HUD shows `CRYSTALS n/10` and checkpoint label; `Esc` pause menu (`Resume`, `Restart`, `Save & Quit` to Title); falling into hazard teleports to active checkpoint and increments retries; exit stays locked below 10 crystals and opens via deterministic C# transform tween at 10; entering exit opens Victory screen (time, retries; `Play Again`, `Title`). `Play Again` deletes the save and calls `ReloadCurrentScene()`. Collected crystals count at most once and move to `y = -1000` (never scale `0`). Camera follows player via `World.SetTransform`.
  - **Save:** Slot `ruins` via `context.Saves` (`atlantis.save/1`) storing scene GUID, checkpoint id, retries, play time, and collected crystal GUIDs; `Continue` calls `LoadScene(level)` and restores state in `OnSceneLoaded`.
  - **Audio & Licenses:** Three self-synthesized 16-bit mono 22050 Hz PCM WAVs under `assets/audio/` (`pickup.wav`, `jump.wav`, `bgm_loop.wav`, total ≤ 64 KB), documented in `examples/csharp/RuinsAdventure/ASSET_LICENSES.md` (project-authored, CC0). No `.gitattributes` change.
- **R2 — Committed Replays & Local CTest Replay Gate:**
  - Commit three replays under `examples/csharp/RuinsAdventure/replays/`:
    - `full_clear.atlantis-replay.jsonl`: Title → `Start` → one deliberate fall + checkpoint retry → collect 10 crystals → exit → Victory → `Play Again` (assert reset to `0/10`).
    - `save_quit.atlantis-replay.jsonl`: `Start` → collect 4 crystals → reach checkpoint B → `Esc` → `Save & Quit`.
    - `continue.atlantis-replay.jsonl`: Title → `Continue` → assert 4 crystals restored → finish to Victory.
  - Generate replays once via a scripted builder in `Atlantis.Engine.Tests` and commit them; tests verify the committed files.
  - Add CTest suites (label `csharp`; live also `gpu`): `csharp: engine ruins-adventure-headless` (`ReplayRunner` + `HeadlessSceneManager(title, [level])` + shared `MemorySaveStore` across `save_quit` → `continue`) and `csharp: engine ruins-adventure-live` (cooks sample, runs `full_clear` on live Vulkan `GameHost.Run`, `VVL_HITS=0`).
- **R3 — Additive `atlantis.game_timing/1` Fields & Report-Only Baseline:**
  - Extend `FrameTimingSummary` in `FrameTiming.cs` (same schema id `"atlantis.game_timing/1"`) with additive init-only properties (preserving positional constructor compatibility): `StartupMs` (process start → end of first `RunFrame`), `FrameP50Ms`, `FrameP95Ms`, `FrameP99Ms` (preallocated fixed histogram: 0.05 ms buckets up to 250 ms, allocated before loop so `TotalAllocatedBytes` remains `0` in steady loop), `FrameMaxMs` (exact), and `PeakWorkingSetBytes` (sampled after loop).
  - Commit report-only baseline `examples/csharp/RuinsAdventure/baselines/amd-radeon-rx-7900-xt-windows-60hz/ruins_adventure.timing.json` (median of 3 Release published-package runs of `full_clear --timing-json`). No gate enforcement changes.
- **R4 — Relocated-SDK & Published Package E2E:**
  - Copy sample to a temp directory, run `atlantis_project test --replay replays/full_clear.atlantis-replay.jsonl --json`, `publish --config Release`, delete the relocated SDK, then run the published executable with `--replay` (`full_clear`) and the `save_quit` → `continue` pair sharing `--save-dir` (`VVL_HITS=0`).

## Design

```mermaid
flowchart TD
    T["Title (MenuScreen: Start / Continue / Quit)"] --> L["Ruins Level (10 Crystals, Checkpoints A/B, Exit Gate)"]
    L -->|"Esc"| P["Pause (Resume / Restart / Save & Quit)"]
    P -->|"Save & Quit"| T
    T -->|"Continue (loads slot 'ruins')"| L
    L -->|"10/10 + Exit Trigger"| V["Victory (Play Again / Title)"]
    V -->|"Play Again (delete save + Reload)"| L
```

## Architectural Impact

**Yes** — recorded in [ADR 0257](../adr/0257-ruins-adventure-sample-local-replay-gate-and-additive-game-timing.md) (standalone public-API sample with CC0 audio, local CTest replay gate in place of absent CI workflows, and additive allocation-free `atlantis.game_timing/1` fields with a report-only baseline).

## Alternatives Considered

- **Upgrade `RuinsPrototype` in place:** Rejected — breaks the existing M2A exit-gate fixture and replay contract.
- **Add GitHub Actions replay CI workflow:** Rejected — no CI pipeline exists and `docs/process/ci-strategy.md` requires a dedicated CI spec first.
- **Introduce a new `atlantis.game_perf/1` schema/tool:** Rejected — additive optional fields under `atlantis.game_timing/1` avoid redundant tooling.
- **Include a glTF skeletal-skinned hero in the sample:** Deferred — keeps M3-4 text-authored and self-contained; skinning stays verified by Spec 0211 tests.

## Verification Plan

1. **Managed & Live Vulkan CTest (`ctest -L csharp`):** 100% pass including `ruins-adventure-headless`, `ruins-adventure-live` (`VVL_HITS=0`), and existing `live-batch-record` zero-loop-allocation check.
2. **Relocated-SDK & Zero-SDK E2E (`R4`):** `atlantis_project test --replay` + `publish --config Release` + SDK deleted + standalone `full_clear` and `save_quit` → `continue` (`VVL_HITS=0`).
3. **Baseline & Applicability:** Capture median-of-3 Release published-package timing baseline (`R3`); check `atlantis_runtime --gate --applies` (expected `applies:false`, zero native changes) and record output verbatim.
