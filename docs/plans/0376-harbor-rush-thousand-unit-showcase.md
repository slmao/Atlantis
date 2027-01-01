# Plan 0376: HarborRush 1,000-Unit Showcase, Multi-Workload Telemetry & Cross-Runtime Verification

- **Spec:** [Spec 0376](../specs/0376-harbor-rush-thousand-unit-showcase.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by slmao (Spec 0376, Plan 0376, ADR 0406)

## Milestones & Sequencing

`M1` → `M2` → `M3` → `M4`:
1. **M1 (`Spec R2/R3`):** Extend `BehaviorIrEngine` (`Reset()`, active actor snapshots, active-camera `.scene.txt` loader, frustum projection/coverage helper, canonical input-stream JSON loader) and `PrototypeManifestModels` / `PrototypeProjectScaffolder` (optional `workloads` & `inputStreams` staging, generic pooled 3D actor instance spawning/transform sync, `Pause`/`Restart`/win-loss HUD, `--schedule`/`--input-stream`/`--workload-report`).
2. **M2 (`Spec R1`):** Author `examples/threejs_prototypes/HarborRush/` strictly on the `templates/threejs_prototype/` SDK (`HR-Play` + 4 policies + `human_kbm`/`human_touch` streams, `HR-1K` sustained 1,000-unit workload, `HR-3K` diagnostic stress, browser `InstancedMesh` rendering + start/pause/restart/HUD), run `validate` & `export-bundle`, and zero-edit import into `examples/csharp/HarborRush/`.
3. **M3 (`Spec R4`):** Register `HarborRush.Launcher` in `tests/csharp/CMakeLists.txt` and add **`PB-39`–`PB-44`** (zero-edit `HarborRush` determinism & 4/4 strict parity, keyboard/mouse vs touch stream parity, `HR-1K` ticks `301..900` = `1000` logical/bound/visible/projected telemetry, `HR-3K` `3000` peak diagnostic telemetry, `Reset()`/`Pause` + win/loss state transitions, 2-iteration hierarchy+wave authoring drill).
4. **M4 (`Spec R4`):** Run cross-runtime verification (Node export, Chromium live preview check, C# Release/Debug `PB-01..PB-44` + `Rules`/`Experiment`/`Playtest`/`WebExport`/Python suites, Windows live `GameHost` headless `VVL = 0` + visual PNG screenshots for `HR-Play` and `HR-1K` peak), governance checks, and open PR.

## Files / Modules Touched

- **Docs:** `docs/specs/0376-*.md`, `docs/plans/0376-*.md`, `docs/adr/0406-*.md`, `docs/specs/README.md`.
- **Core & Bridge:** `src/csharp/Atlantis.Rules.Core/BehaviorIrEngine.cs`, `src/csharp/Atlantis.PrototypeBridge/{PrototypeManifestModels,PrototypeProjectScaffolder}.cs`, `templates/threejs_prototype/src/sdk/define_prototype.ts`.
- **Showcase & Tests:** `examples/threejs_prototypes/HarborRush/**`, `examples/csharp/HarborRush/**`, `tests/csharp/Atlantis.PrototypeBridge.Tests/{Atlantis.PrototypeBridge.Tests.csproj,Program.cs}`, `tests/csharp/CMakeLists.txt`.

## Verification Checklist

- [x] 3-game strict parity: `BeaconRelay`, `PulseCorridor`, `HarborRush` (12/12 policies, `0` divergent ticks) + `HR-Play` KBM/touch identical digests.
- [x] `HR-1K` & `HR-3K` telemetry: `HR-1K` ticks `301..900` maintain `logicalActive == sceneBound == frustumVisible == 1000` (`minArea=188.8 px²`, live `submittedInstances=1012`, `0` removals); `HR-3K` reports peak `3000` diagnostic stats.
- [x] Multi-runtime & 2-iteration drill: Chromium browser preview (`three.js r174`, Pause/Restart verified), Node bundle export, C# offline, Windows relocated live `GameHost` (`VVL = 0`, `HR-Play` & `HR-1K` PNG captures verified), and 2-iteration hierarchy+wave drill PASS.
- [x] Suites & governance: `PB-01..PB-44` (Release & Debug), `Rules` (31/31), `Experiment` (EX-01..07), `Playtest` (76/76), `WebExport` (133/133), `self_test.py --fast-ci`, `ablation_self_test.py`, `check_csharp_rules.cmake`, `check_editor_app_packages.cmake`, `--gate --applies` (`false`), `git diff --check`, Markdown links (`0` broken).

## Rollback & Definition of Done

Revert PR cleanly (zero C++/shader/C ABI/NuGet edits; `BeaconRelay` and `PulseCorridor` byte-identical). Follows [definition-of-done.md](../process/definition-of-done.md).
