# Spec 0226: External Timed-Racing Sample, Public SDK Guide & Zero-SDK Ship Validation (M4-7)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0226](../plans/0226-m4-external-timed-racing-validation.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md), [ADR 0259](../adr/0259-scene-component-sidecar-and-prepare-commit-binding.md), [ADR 0262](../adr/0262-builtin-scene-physics-components-and-transform-sync.md), [ADR 0267](../adr/0267-m4-external-sdk-validation-and-second-genre-contract.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **M4-7** (the **M4 Exit Gate**) proving that a brand-new second game genre — a **Timed-Racing** game (`examples/csharp/TimedRacing/`) — can be authored, tuned without recompiling C#, asset-swapped via glTF, fault-diagnosed, replay-verified, and shipped as a runnable **zero-SDK** standalone Windows package using **strictly the frozen public M1–M4 SDK and documentation** (**zero changes to `src/` — neither C++ engine/runtime/rendering/tools/editor nor `src/csharp/`**):
1. **Standalone Timed-Racing Game (`R1`):** Add `examples/csharp/TimedRacing/` built exclusively against `ATLANTIS_SDK_ROOT/sdk/dotnet/Atlantis.Sdk.props` with two scenes (`title`, `circuit`), 100% scene-driven `BoxCollider`/`TriggerBox` + custom `[AtlantisComponent]` (`RaceGateConfig`, `RacerTuningConfig`) sidecars, ordered checkpoint sequence (`0 -> 1 -> 2 -> 3 -> Finish`), instant reset, persistent best-lap save (`atlantis.save/1`), 2D HUD/menus, PCM `.wav` SFX, and deterministic replays (`complete_lap`, `reset_and_beat_record`).
2. **Self-Contained Public SDK Quickstart (`R2`):** Add `docs/sdk-quickstart.md` documenting the end-to-end external developer workflow (`atlantis_doctor`, `atlantis_project create|build|run|test|import-gltf|check|publish`, `Atlantis.Editor --project`, `[AtlantisComponent]` & sidecar tuning, structured diagnostics, and zero-SDK shipping) using only public SDK interfaces.
3. **Relocated-SDK External Walkthrough, Three-Path Parity & Friction Log (`R3`):** Execute the full M4 Exit Gate from a relocated Release Windows SDK copy (`%TEMP%`, detached from repo/CMake):
   - Timed clean-start walkthrough (`< 10 min` target) including data-only `RacerTuningConfig.MaxSpeed` sidecar tuning (`buildCached=true`, faster lap time verified with zero C# recompile).
   - glTF prop `import-gltf` + `--reimport` preserving stable GUIDs (`atlantis_project check --json` healthy).
   - Rule edit + deliberate compile error (`build --json` `file:line:col`) + incremental recovery.
   - Deterministic replay parity across **Headless** (`timed-racing-headless`), **Live Vulkan** (`timed-racing-live`), and **Zero-SDK Published Package** (SDK & project source deleted prior to launching `TimedRacing.exe`, `VVL_HITS=0`), plus a recorded **Friction & Gap Log** feeding M5.

## Problem & Goals

- M3 (`RuinsAdventure`) and M4-1..M4-6 built every foundational gameplay/tooling piece (`atlantis.scene_components/1`, entity lifecycle, scene-driven physics, Inspector authoring, fast incremental iteration & diagnostics, and scale stress benchmarks), but all samples so far evolved inside the same platformer vertical slice (`RuinsPrototype`/`RuinsAdventure`).
- **Goals:** Validate Atlantis's public SDK honestly on an independent second genre (timed racing) with **zero engine/SDK source modifications**, verify the `< 10 min` clean-SDK walkthrough and zero-SDK shippable package, and capture any remaining public-SDK friction honestly as M5 backlog inputs.

## Non-Goals

- **Zero changes to any engine, tool, editor, or SDK implementation under `src/`** (both C++ `src/core/`..`src/tools/`, `src/editor_app/`, and managed `src/csharp/` stay strictly frozen during M4-7). If a blocking defect is discovered, stop and log it transparently rather than sneaking in an unreviewed engine patch.
- No racing AI opponents, wheel suspension/rigidbody physics, or custom shaders — stay cleanly within M4's public `Atlantis.Engine` surface (`PhysicsWorld`, `BoxCollider`, `TriggerBox`, `ComponentStore`, `IEntityCommands`, `IHudView`, `IAudioView`, `ISceneManager`, `ISaveStore`).

## Requirements

- **R1 — `examples/csharp/TimedRacing/` (Pure Public SDK Second Game):**
  - Valid `atlantis.project.json`, `ASSET_LICENSES.md`, `assets/asset_catalog.txt`, `assets/meshes/block.mesh.txt`, `assets/scenes/{title,circuit}.scene.txt`, `assets/audio/{checkpoint,finish}.wav`, `gameplay/scenes/<circuit-guid>.components.json`, `src/GameLogic/{GameLogic.csproj,TimedRacingComponents.cs,TimedRacingModule.cs}`, and `src/Launcher/{Launcher.csproj,Program.cs}` — zero references to repository paths or CMake.
  - Custom `[AtlantisComponent]` types: `RaceGateConfig` (`GateIndex`, `IsFinish`, `BoostImpulse`) and `RacerTuningConfig` (`MaxSpeed`, `Acceleration`, `SteeringRate`, `Drag`), paired with built-in `BoxCollider` track walls and `TriggerBox` gates synced via `PhysicsWorld.SyncFromScene` (zero hardcoded gate/wall AABBs in C#).
  - Strict ordered checkpoint progression (`0 -> 1 -> 2 -> 3 -> Finish`: out-of-order gate hits are ignored), boost pad impulse, `Reset` action (`R`) / menu `RESTART` cleanly resetting timer and gate progress, persistent best-lap save via `ISaveStore` (`atlantis.save/1`), 2D HUD (`TIME`, `GATE`, `SPEED`, `BEST`, `NEW RECORD!`) and Title/Pause/Finish menus.
  - Committed sparse replays (`replays/complete_lap.atlantis-replay.jsonl`, `replays/reset_and_beat_record.atlantis-replay.jsonl`) and report-only Release timing baseline (`baselines/<machine>/timed_racing.timing.json`).

- **R2 — Public SDK Quickstart (`docs/sdk-quickstart.md`):**
  - Concise external-developer walkthrough covering SDK verification (`atlantis_doctor`), scaffolding/opening (`atlantis_project create`, `Atlantis.Editor --project`), authoring `[AtlantisComponent]` & `.components.json` sidecars, glTF import/reimport, incremental build/diagnostics (`build --json`, `test --json`), replay verification, and zero-SDK `publish`.

- **R3 — Local CTest Gate & Relocated-SDK Zero-SDK Exit Verification:**
  - Add `csharp: engine timed-racing-headless` and `csharp: engine timed-racing-live` to `tests/csharp/CMakeLists.txt` (exercising `TimedRacingModule` through `Atlantis.Engine.Tests` with zero modifications to `src/`).
  - Execute the complete relocated Release SDK exit walkthrough in `%TEMP%` (detached from repo):
    1. Timed walkthrough (`atlantis_doctor` -> `build --json` -> data-only `RacerTuningConfig.MaxSpeed` edit with `buildCached=true` -> verify faster lap time in replay, total `< 10 min`).
    2. `import-gltf` + `--reimport` of a track prop glTF + `atlantis_project check --json` (`ok=true`).
    3. Deliberate C# compile error -> `build --json` pinpoints exact `file:line:col` -> fix recovers cleanly.
    4. `atlantis_project publish` -> delete relocated SDK & project source -> run zero-SDK `TimedRacing.exe --replay complete_lap.atlantis-replay.jsonl --timing-json ...` -> verify identical lap result, saved best time, and `VVL_HITS=0`.
  - Document any observed SDK friction/gaps in the PR body (and `docs/project-blueprint.md` M4 completion summary) as concrete M5 inputs.

## Design

```mermaid
flowchart LR
    SDK["Relocated Release SDK (Zero Repo Access)"] --> TR["TimedRacing (atlantis.project.json + Sidecar JSON)"]
    TR --> DATA["Data-Only Tuning (RacerTuningConfig.MaxSpeed, buildCached=true)"]
    TR --> GLTF["Asset Swap (import-gltf --reimport + check --json)"]
    TR --> DIAG["Rule Edit & Fault Diagnosis (build --json file:line)"]
    TR --> PUB["atlantis_project publish -> Delete SDK -> Zero-SDK TimedRacing.exe (VVL=0)"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0267](../adr/0267-m4-external-sdk-validation-and-second-genre-contract.md) (freezing all engine/SDK code under `src/` during external second-genre validation and establishing the M4 Exit Gate evidence protocol: timed walkthrough, zero-SDK published package, three-path replay parity, and public friction log).

## Alternatives Considered

- **Reuse `RuinsAdventure` with a racing mode flag instead of a standalone second game:** Rejected — fails to verify clean project creation, independent manifest/sidecar/replay structure, and zero hidden platformer assumptions in the public SDK.
- **Bundle M5 engine optimizations (C ABI batching / streaming JSON) into M4-7:** Rejected — violates M4's external validation discipline; M4-7 must measure and validate the *shipped* M4 SDK honestly first, then hand exact friction items + M4-6 bottlenecks into M5.

## Verification Plan

1. **C# Rules & CTest (`ctest -L csharp`):** Verify `csharp: rules` (zero NuGet, no forbidden interop in `examples/csharp/TimedRacing/`), `csharp: engine timed-racing-headless`, `csharp: engine timed-racing-live` (`VVL_HITS=0`), and all existing C# suites pass 100%.
2. **Relocated Release SDK Exit Gate Walkthrough:** Run the detached `%TEMP%` walkthrough (timed `< 10 min`, data-only tuning with `buildCached=true`, glTF import/reimport, fault diagnosis, `publish` -> delete SDK/source -> zero-SDK `TimedRacing.exe` replay parity + `VVL_HITS=0`) and commit `examples/csharp/TimedRacing/baselines/<machine>/timed_racing.timing.json`.
3. **Gate & Freeze Verification:** Confirm `git diff` touches zero files under `src/`, `shaders/`, `templates/`, `.github/`, or `tests/performance/baselines/`, and `atlantis_runtime --gate --applies` reports `applies:false`.
