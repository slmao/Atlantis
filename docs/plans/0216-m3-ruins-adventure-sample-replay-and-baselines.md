# Plan 0216: Complete `Ruins Adventure` Sample, Local Replay Gate & Performance Baselines (M3-4)

- **Spec:** [Spec 0216](../specs/0216-m3-ruins-adventure-sample-replay-and-baselines.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0216 R1–R4 (M3-4): standalone `examples/csharp/RuinsAdventure/` sample game on public `Atlantis.Engine` APIs, committed deterministic replays verified by local CTest suites, additive allocation-free `atlantis.game_timing/1` tail/startup/memory fields with a report-only Release baseline, and relocated-SDK zero-SDK E2E verification.

## Milestones

1. **M1 — Sample Project, Scenes, Audio & Launcher (`R1`):**
   - Create `examples/csharp/RuinsAdventure/` (`atlantis.project.json`, `assets/asset_catalog.txt`, copied `assets/meshes/block.mesh.txt`, `assets/scenes/title.scene.txt`, `assets/scenes/ruins_level.scene.txt` with GUID prefix `21600000-0000-4000-8000-…`).
   - Synthesize and commit `assets/audio/{pickup,jump,bgm_loop}.wav` (16-bit mono 22050 Hz PCM, total ≤ 64 KB) and `ASSET_LICENSES.md` (project-authored, CC0).
   - Add `src/GameLogic/GameLogic.csproj`, `src/Launcher/Launcher.csproj`, and `src/Launcher/Program.cs` (supporting `--catalog`, `--scene-guid`, `--sdk-root`, `--max-frames`, `--replay`, `--record-replay`, `--timing-json`, `--save-dir`, `--no-validation`, modeled on `templates/blank_csharp/src/Launcher/Program.cs`).
2. **M2 — `RuinsAdventure` Gameplay Module (`R1`):**
   - Implement `RuinsAdventureComponents.cs` (`[AtlantisComponent]` types with unique names, e.g. `AdventureProgress`, `AdventureCrystal`, avoiding clashes with `RuinsPrototype` in the shared test assembly), `RuinsAdventureLevel.cs` (platform/crystal/checkpoint/hazard/exit definitions), and `RuinsAdventureModule.cs` (Title/Pause/Victory `MenuScreen`s, HUD counter & checkpoint label, `PhysicsWorld`/`CharacterController`/`TriggerVolume`, gate open tween at 10/10, collected crystal park at `y = -1000`, camera follow, audio triggers, save slot `ruins`, clean restart).
3. **M3 — Additive `atlantis.game_timing/1` Fields (`R3`):**
   - Extend `FrameTimingSummary` in `src/csharp/Atlantis.Engine/FrameTiming.cs` with init-only `StartupMs`, `FrameP50Ms`, `FrameP95Ms`, `FrameP99Ms`, `FrameMaxMs`, and `PeakWorkingSetBytes` (keeping positional constructor source-compatible).
   - Instrument `src/csharp/Atlantis.Engine/GameHost.cs` using a preallocated 0.05 ms-bucket histogram (0–250 ms) allocated before the frame loop, and sample peak working set after the loop.
4. **M4 — Replays, Tests, Relocated E2E, Baseline & Docs (`R2–R4`):**
   - Add scripted replay builder in `tests/csharp/Atlantis.Engine.Tests/Program.cs`, generate and commit `examples/csharp/RuinsAdventure/replays/{full_clear,save_quit,continue}.atlantis-replay.jsonl`.
   - Link the three sample `GameLogic` files in `tests/csharp/Atlantis.Engine.Tests/Atlantis.Engine.Tests.csproj`, add `SOURCE_DIRS` entry and `ruins-adventure-headless` / `ruins-adventure-live` suites in `tests/csharp/CMakeLists.txt`.
   - Run full `ctest -L csharp`, relocated-SDK `test --replay` + `publish --config Release` + zero-SDK E2E (`full_clear`, `save_quit` → `continue`), capture median-of-3 Release timing baseline under `examples/csharp/RuinsAdventure/baselines/amd-radeon-rx-7900-xt-windows-60hz/ruins_adventure.timing.json`, verify `--gate --applies`, and sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files Touched (expected)

- `examples/csharp/RuinsAdventure/atlantis.project.json`, `examples/csharp/RuinsAdventure/ASSET_LICENSES.md` (new)
- `examples/csharp/RuinsAdventure/assets/asset_catalog.txt`, `examples/csharp/RuinsAdventure/assets/meshes/block.mesh.txt`, `examples/csharp/RuinsAdventure/assets/scenes/title.scene.txt`, `examples/csharp/RuinsAdventure/assets/scenes/ruins_level.scene.txt` (new)
- `examples/csharp/RuinsAdventure/assets/audio/pickup.wav`, `examples/csharp/RuinsAdventure/assets/audio/jump.wav`, `examples/csharp/RuinsAdventure/assets/audio/bgm_loop.wav` (new)
- `examples/csharp/RuinsAdventure/src/GameLogic/{GameLogic.csproj,RuinsAdventureModule.cs,RuinsAdventureLevel.cs,RuinsAdventureComponents.cs}` (new)
- `examples/csharp/RuinsAdventure/src/Launcher/{Launcher.csproj,Program.cs}` (new)
- `examples/csharp/RuinsAdventure/replays/{full_clear,save_quit,continue}.atlantis-replay.jsonl` (new)
- `examples/csharp/RuinsAdventure/baselines/amd-radeon-rx-7900-xt-windows-60hz/ruins_adventure.timing.json` (new)
- `src/csharp/Atlantis.Engine/FrameTiming.cs`, `src/csharp/Atlantis.Engine/GameHost.cs` (modified)
- `tests/csharp/Atlantis.Engine.Tests/Atlantis.Engine.Tests.csproj`, `tests/csharp/Atlantis.Engine.Tests/Program.cs`, `tests/csharp/CMakeLists.txt` (modified)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to `src/rhi/`, `src/vulkan_backend/`, `src/render_graph/`, `src/renderer/`, `src/asset_system/`, `src/world/`, `src/connection/`, `src/remote/`, `src/authoring/`, `src/editor_app/`, `src/runtime/` (including `capi/`), `src/tools/`, `shaders/`, `templates/`, `examples/csharp/RuinsPrototype/`, or `.github/`. Zero new dependencies.

## Verification Checklist

- [ ] `ctest -L csharp` passes 100%, including `ruins-adventure-headless`, `ruins-adventure-live` (`VVL_HITS=0`), and existing `live-batch-record` zero-loop-allocation assertion.
- [ ] Relocated-SDK E2E (`atlantis_project test --replay replays/full_clear.atlantis-replay.jsonl --json` → `publish --config Release` → delete SDK → run published exe for `full_clear` and `save_quit` → `continue` with `--save-dir`) passes cleanly (`VVL_HITS=0`).
- [ ] Median-of-3 Release baseline committed under `examples/csharp/RuinsAdventure/baselines/amd-radeon-rx-7900-xt-windows-60hz/ruins_adventure.timing.json` with `startupMs`, `frameP50Ms`/`P95`/`P99`/`Max`, and `peakWorkingSetBytes`.
- [ ] `atlantis_runtime --gate --applies` checked (expected `applies:false` / N/A since no native files change) and recorded verbatim.

## Rollback & Definition of Done

Revert the implementation PR commit; `RuinsAdventure` is an isolated sample, timing additions are strictly additive under `atlantis.game_timing/1`, and no native engine or gate file is touched. See [definition-of-done.md](../process/definition-of-done.md).
