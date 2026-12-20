# Project AGENTS.md — Atlantis Standalone C# Project (Phase 02 Ready)

## Layout & Constraints

- `atlantis.project.json` — project manifest locking `engineVersion`, `entryScene`, `entrySceneGuid`, `assetsRoot`, and C# projects.
- `assets/` & `content/` — hand-authored assets, glTF imports (`atlantis_project import-gltf`), and `assets/asset_catalog.txt`.
- `gameplay/scenes/` — optional per-scene `*.components.json` data sidecars validated by `atlantis_project check|build`.
- `src/Launcher/` — thin host entrypoint (`GameHost.Run`) forwarding CLI options (`--replay`, `--timing-json`, `--profile-json`, `--trace-json`, `--fail-on-assertion`).
- `src/GameLogic/` — pure managed C# gameplay assembly: **zero direct P/Invoke, zero `unsafe` pointers, zero `System.Runtime.InteropServices` native imports** (preserves iOS Mono AOT + Interpreter hot-update viability per ADR 0243/0246).

## Atlantis.Engine Gameplay SDK (M1–M5)

- **Systems & Scheduling:** Derive `GameModule` from `SystemGameModule`, implement `IGameSystem` (`FixedPrePhysics`, `FixedSimulation`, `FixedPostPhysics`, `RenderUpdate`), and register via `ConfigureSystems(SystemScheduler)`.
- **Data & Queries:** Declare `[GameplayComponent]` unmanaged structs (auto-registered by source generator), query via `context.Components.Query<T1..T4>()`, and queue deferred spawns/mutations via `context.Commands`.
- **Events & Behaviours:** Use `context.Events` (`EventBus`) for zero-allocation typed struct events (including `AnimationEvent`), and `BehaviourHost` + `EntityBehaviour` for lightweight entity scripts.
- **Animation & Async Assets:** Use `AnimationGraph` / `AnimatorHost` (`context.Animation`) for blendable skeletal playback and `context.Assets` (`IAssetLoader`) for non-blocking background mesh/texture loads.
- **Profiling & Playtest Trace:** `SystemGameModule` auto-exports per-system CPU/GC budgets (`atlantis.gameplay_profile/1`) when `--profile-json` is passed. Record deterministic gameplay checkpoints, metrics, and rule verdicts through `context.Trace` (`IPlaytestTrace`, `0 B` when disabled; emits `atlantis.playtest_trace/1` on `--trace-json`).

## Verification & Automated Playtesting (Windows PowerShell)

1. Environment & C ABI health check:
   `& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_doctor.exe" --project . --json`
2. Offline asset, reference, and component-sidecar check:
   `& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" check --project . --json`
3. Incremental cook + C# build:
   `& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" build --project . --json`
4. Automated smoke / replay playtest with timing, per-system profile, and trace assertions:
   `& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" test --project . --frames 15 --timing-json .atlantis/timing.json --profile-json .atlantis/profile.json --trace-json .atlantis/trace.json --fail-on-assertion --json`
   (Replace `--frames 15` with `--replay <path.jsonl>` for deterministic input playback; exit code `1` if any `context.Trace.AssertRule` fails.)
5. Standalone Windows package:
   `& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" publish --project . --config Release`
