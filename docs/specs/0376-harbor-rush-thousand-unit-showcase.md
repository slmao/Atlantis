# Spec 0376: HarborRush 1,000-Unit Showcase, Multi-Workload Telemetry & Cross-Runtime Verification

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0376](../plans/0376-harbor-rush-thousand-unit-showcase.md)
- **Approval:** Approved by slmao (joint review of Spec 0376, Plan 0376, ADR 0406)
- **Related ADR(s):** [ADR 0406](../adr/0406-harbor-rush-workload-telemetry-and-generic-actor-rendering.md) (Accepted; extends [ADR 0403](../adr/0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md) & [ADR 0405](../adr/0405-threejs-prototype-sdk-template-and-behavior-ir-v2.md))

## Summary

Deliver **BR-P1B**: (1) a real multi-workload Three.js playable showcase **`HarborRush`** authored strictly via the `templates/threejs_prototype/` SDK (`HR-Play`, `HR-1K`, `HR-3K`) and migrated zero-edit into `examples/csharp/HarborRush/`; (2) generic `Atlantis.Rules.Core` / `Atlantis.PrototypeBridge` support for optional manifest `workloads` & `inputStreams`, live pooled 3D actor instance rendering via existing `IEntityCommands.Spawn`/`SetTransforms`, start/pause/restart + win/loss HUD, and per-tick `atlantis.workload_telemetry/1` visibility/projection reporting (zero per-game branches, zero C++/shader/C ABI/NuGet edits).

## Non-Goals

- Auto-optimization passes `O1–O5` (M4 / BR-P2) or paired Windows W1 / Android A1 benchmark & 30-min soak campaigns (M5 / BR-P3).
- Any edits to C++ `src/`, `shaders/`, C ABI, `src/editor_app/`, or `NuGet.config`.
- Changing `BeaconRelay` (Path A) or `PulseCorridor` (Path B v1) behavior or outputs.

## Requirements

- **R1 — `HarborRush` Playable Three.js Showcase (`examples/threejs_prototypes/HarborRush/`):**
  - Fixed top-down camera, 3 harbor channels (sub-tracked for non-overlapping screen coverage), 4 protected defense anchors (core, pier beacon, 2 sentries), 2 writable active-skill nodes (`barrage_north`, `barrage_south`), >= 2 actor archetypes (`skiff`, `barge`), >= 2 active trigger zones (`enterZone` breach + `oneShot` bonus buoy), `xorshift64star` PRNG, start/pause/restart, and win/loss HUD; 100% original procedural Three.js assets.
  - **`HR-Play`:** 60 Hz, 1,800 ticks, 4 policies (`NoOp`, `BarrageNorth`, `BarrageSouth`, `SweepAlt`) plus canonical human keyboard/mouse and equivalent touch input streams (`gameplay/inputs/{human_kbm,human_touch}.input.json`) producing bit-identical tick digests.
  - **`HR-1K` (Primary Load):** spawns 4 units/tick across ticks `1..250` (`1,000` units total); ticks `301..900` sustain **1,000 concurrent alive, scene-bound, in-frustum, moving units** with distinct projected screen coverage (`0` removals in `301..900`), then enter live combat in `901..1800`.
  - **`HR-3K` (Diagnostic Stress):** same harbor semantics at 12 units/tick across `1..250` (**3,000 peak concurrent alive** in `301..900`, never counting cumulative spawns as concurrent), diagnostic-only (records peak alive, frame/tick time, managed allocation bytes, degradation) without replacing `HR-1K`.
- **R2 — Generic Workload/Input Manifest Extensions & Actor Instance Rendering (`ADR 0406 D1–D2`):**
  - Extend `atlantis.threejs_prototype/1` & `PrototypeProjectScaffolder` with optional `workloads` (`Record<string, string>` schedule paths) and `inputStreams` (`Record<string, string>` canonical `{tick, sequence, actionId, value}` files), staged via `runtimeData` and `Launcher.csproj` without altering v1/existing manifests.
  - Generated v2 `IGameModule` resolves prototype mesh/material `AssetGuid`s from `.scene.txt` using `presentation.actorMeshes`, spawns/pools/batch-updates real 3D actor entities via `IEntityCommands.Spawn` + `IWorldView.SetTransforms`, wires `Pause` (`P`) / `Restart` (`R`) and `PLAYING / PAUSED / VICTORY / DEFEAT` HUD, and supports CLI flags `--schedule <path>`, `--input-stream <path>`, and `--workload-report <path>`.
- **R3 — Verifiable Per-Tick Workload Telemetry (`atlantis.workload_telemetry/1`, `ADR 0406 D3`):**
  - `BehaviorIrEngine` exposes read-only active actor snapshots, `Reset()`, and pure-math frustum/screen-coverage projection against the scene's active camera; live `GameHost` additionally records `ctx.Diagnostics.LastFrameStats.SubmittedDrawItems` / `MainPassDraws` / `MainPassCulled`.
  - Each sampled tick in `atlantis.workload_telemetry/1` reports `tick`, `logicalActive`, `sceneBound`, `frustumVisible`, `submittedInstances`, `minProjectedAreaPx`, `maxProjectedAreaPx`, `occludedSampleCount`, `tickMs`, and `gcAllocatedBytes`.
- **R4 — Multi-Runtime & Two-Iteration Verification:**
  - Zero-edit import of `HarborRush` to `examples/csharp/HarborRush/` (zero manual C#/`.scene.txt` edits, zero game-name branches in engine/bridge code); register `HarborRush.Launcher` in `tests/csharp/CMakeLists.txt`.
  - Verify all 3 games (`BeaconRelay`, `PulseCorridor`, `HarborRush`) pass 4/4 strict parity; verify `HR-Play` keyboard/mouse vs touch input stream parity; execute a clean 2-iteration template authoring drill (1 hierarchy transform edit + 1 skill/wave edit) with zero-edit re-import & strict parity; verify Chromium browser preview, Node export, C# offline, and Windows relocated live `GameHost` (`--headless`, `VVL = 0`, visual screenshot capture of `HR-Play` and `HR-1K` at tick `600` showing 1,000 ships + HUD).
  - Add **`PB-39`–`PB-44`** in `Atlantis.PrototypeBridge.Tests`.

## Architectural Impact

**Yes** — see [ADR 0406](../adr/0406-harbor-rush-workload-telemetry-and-generic-actor-rendering.md) (Accepted).
