# Spec 0372: Prototype Bridge Hardening — Live Host Execution, Rolling Per-Tick Parity & Contract Soundness

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0372](../plans/0372-prototype-bridge-hardening-runtime-execution-and-parity-soundness.md)
- **Approval:** Approved by slmao (joint review of Spec 0372, Plan 0372, ADR 0402)
- **Related ADR(s):** [ADR 0402](../adr/0402-prototype-bridge-host-execution-rolling-parity-and-contract-hardening.md) (Accepted, amends [ADR 0399](../adr/0399-threejs-prototype-contract-native-bridge-and-parity-trace-gate.md) & [ADR 0400](../adr/0400-declarative-behavior-ir-shared-runtime-and-zero-translation-bridge.md)), [ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) (Accepted)

## Summary

Close all 18 findings (`B1–B4`, `M1–M9`, `m1–m4`, `Nit`) from the independent audit of Path A ([Spec 0367](0367-threejs-prototype-to-atlantis-native-bridge-and-parity-gate.md)) and Path B ([Spec 0368](0368-declarative-behavior-ir-and-zero-translation-native-bridge.md)) in one cohesive hardening PR: wire Path B generated `IGameModule` + standalone `Exe` `Launcher` projects to genuinely execute `BehaviorIrEngine`; harden `verify-parity` with manifest-exact policy sets, live provenance binding (`behaviorIrSha256` / `scheduleSha256` / `protectionSha256` / `sceneSha256`), and per-tick rolling dynamic digests; upgrade C# and TS scene world-position resolution to full 4×4 affine hierarchies (`matrix`/TRS + YXZ Euler gimbal-lock fix + shared `float` quantization); unify the safe-integer arithmetic domain, LF/BOM normalization, atomic overwrite backup-swap, async importer timeouts, and fixed-timestep manifest-driven Three.js browser loops — with zero C++, shader, C ABI, Editor App, NuGet, or `official_30_rounds.json` changes.

## Motivation / Problem Statement

Independent audit (`Atlantis_PrototypeBridge_Review_86bce1dc.md`) proved four blockers and nine majors on `86bce1dc`:
1. Generated Path B `PulseCorridorModule.OnFixedTick` only incremented `_tick++` without running `BehaviorIrEngine`, and both `BeaconRelay` and `PulseCorridor` pointed `launcherProject` at a `Library` `.csproj` with no runnable `Exe` entry (`B1`, `M9`).
2. `verify-parity --prototype` accepted partial policy subsets (`1/1 PASS` when 3 of 4 policies were deleted from both dirs), accepted stale traces after mutating `behavior_ir.json`, and missed 13/1800 intermediate-tick divergences between 300-tick checkpoints (`B2`, `B3`).
3. Both C# and TS offline position loaders summed translations without parent rotation/scale (and TS ignored glTF `matrix`), causing both sides to pass parity with wrong scores vs. Three.js `Object3D.getWorldPosition` (`B4`).
4. Edge-case gaps in glTF multi-primitive handling (`M1`), `--gltf-importer` external `.bin` staging (`M2`), ±90° YXZ Euler gimbal lock (`M3`), JS `2^53` / C# `Int64` overflow (`M4`), Path A CRLF/BOM handling (`M5`, `m2`), refresh-rate-coupled browser loops (`M6`, `m4`), overwrite data-loss window (`M7`), synchronous importer timeout (`M8`), float/double `-0.00005` rounding (`m1`), and `TriggerBox`/doc clarity (`m3`, `Nit`).

## Goals

- Deliver real end-to-end host execution: generated Path B `IGameModule` drives `BehaviorIrEngine` on `OnStart`/`OnFixedTick`/`OnShutdown`, and `PrototypeProjectScaffolder` emits a runnable zero-Authoring `src/Launcher/<Name>.Launcher.csproj` (`OutputType=Exe`) wired in `atlantis.project.json`.
- Make `verify-parity --prototype` cryptographically sound against missing policies, stale inputs, and inter-checkpoint dynamic drift.
- Achieve exact world-position parity against Three.js `Object3D.getWorldPosition` across rotated/scaled parent hierarchies, glTF `matrix` nodes, and ±90° gimbal-lock rotations.
- Eliminate all remaining edge-case hazards (`M1–M8`, `m1–m4`, `Nit`) with deterministic regression tests (`PB-14`–`PB-21` + tightened `PB-01`–`PB-13`).

## Non-Goals

- Adding interactive Jolt physics/trigger-zone gameplay settlement rules (`atlantis.behavior_ir/2` remains future work; v1 `triggerZones` explicitly documents component-only persistence per `m3`).
- Implementing multi-primitive mesh splitting in `PrototypeSceneIngestor` (v1 fails closed with `PB_UNSUPPORTED_MULTI_PRIMITIVE` per `M1`).
- Any edits to C++ `src/`, `shaders/`, `src/editor_app/`, `NuGet.config`, `packages.lock.json`, or `benchmarks/p0c_tidefront/tasks/official_30_rounds.json`.

## Requirements

### Functional

- **R1 — Real Path B `IGameModule` Execution & Standalone `Exe` Launcher (`B1`, `M9`):**
  - Path B generated `<Name>Module : IGameModule` loads schedule, `behavior_ir.json`, and `.scene.txt` in `OnStart` (throwing on missing/invalid inputs), steps `BehaviorIrEngine` in `OnFixedTick` up to `TotalTicks` consuming queued manual actions, exposes final variables/summary, and releases state in `OnShutdown`.
  - `PrototypeProjectScaffolder` generates `src/Launcher/<Name>.Launcher.csproj` (`OutputType=Exe`, `AssemblyName=<Name>`, zero `*.Authoring`/`Atlantis.PrototypeBridge` refs, staging `gameplay/*` and `assets/scenes/*` to output/publish) + `src/Launcher/Program.cs` supporting both `GameHost.Run` and `--headless-run --policy <name|all> --trace-out <path>`, and points `atlantis.project.json` `gameplay.launcherProject` to it.
  - Both `examples/csharp/BeaconRelay/` and `examples/csharp/PulseCorridor/` are regenerated with working `Launcher` executables; `PulseCorridor` remains 100% zero-edit output of `import-prototype`.

- **R2 — Manifest-Exact Policy Coverage, Live Provenance & Rolling Per-Tick Parity (`B2`, `B3`):**
  - `ParityGateVerifier.VerifyAgainstPrototype` enforces the exact `manifest.Policies` set as denominator (`ComparisonScope = "prototype_manifest"`), validates `prototypeName`/`tickRateHz`/`totalTicks` against the manifest, and verifies golden traces' `scheduleSha256`, `protectionSha256`, `sceneSha256` (against LF+BOM-normalized source `.gltf`), and Path B `behaviorIrSha256` against the live prototype files on disk (and verifies candidate `scheduleSha256`, `protectionSha256`, `behaviorIrSha256`).
  - `atlantis.parity_trace/1` adds optional `behaviorIrSha256` (mandatory for Path B) and optional `rollingDigest` on checkpoints (mandatory for Path B).
  - Both `BehaviorIrEngine` (C#) and `BehaviorIrRuntime` (TS) compute a per-tick SHA-256 `rollingDigest` folding every tick's variables, action readiness, policy cursor, and active actor states (`itemId`, `lane`, `hp`, `x`, `y`, `z`), and fold `rollingDigest` into every checkpoint's `stateDigest` so zero inter-checkpoint drift can escape detection.

- **R3 — Full 4×4 Affine Hierarchy, Gimbal-Lock Fix & Shared Float Quantization (`B4`, `M3`, `m1`):**
  - C# (`BehaviorIrEngine.LoadWorldPositionsFromSceneTxt`, `BeaconRelaySimulation.LoadWorldPositionsFromSceneTxt`) composes full local TRS (`position`, YXZ `rotation`, `scale`) via `local * parent` in `Matrix4x4` and quantizes world translation once at the end.
  - TS (`resolveGltfWorldPositionsByGuid`, `BeaconRelay/src/export_golden_traces.ts`) supports glTF `matrix` and `translation`/`rotation`(quat)/`scale` composed via `parent * local` and quantizes world translation once at the end.
  - Both sides normalize node coordinates through IEEE-754 single precision (`float` / `Math.fround`) prior to `Round4`, eliminating `-0.00005` `float`/`double` boundary drift (`m1`).
  - `PrototypeSceneIngestor.QuaternionToEulerYxz` computes rotation matrices in `double` and detects ±90° gimbal lock via `Math.Hypot(r31, r33) <= 1e-5`, preserving coupled yaw to `< 1e-3 deg` error (`M3`).

- **R4 — Safe-Integer Domain, Multi-Primitive Guard, Atomic Commit & Importer Hardening (`M1`, `M2`, `M4`, `M7`, `M8`):**
  - `BehaviorIrCodec` & `BehaviorIrRuntime` restrict integer inputs/variables to the JS safe-integer range `[-(2^53 - 1), +(2^53 - 1)]`; C# `AddVar` computes via `Int128` (TS via `BigInt`), clamps `[min, max]` before range checking, and fails closed on unbounded overflow (`M4`).
  - `PrototypeSceneIngestor` fails closed with `PB_UNSUPPORTED_MULTI_PRIMITIVE` when any glTF mesh declares `primitives.Length > 1` (`M1`).
  - `RunNativeGltfImporterVerify` stages all referenced external `.bin` / URI files preserving relative subpaths (`M2`), drains stdout/stderr asynchronously under a single 30 s deadline (`M8`), and reports `NativeGltfImporterVerified` clearly as an opt-in core-glTF verification pass alongside HDR-preserving managed ingestion.
  - `PrototypeProjectScaffolder` commits non-overwrite imports atomically without deleting new targets and performs overwrite via sibling backup-swap + rollback-on-failure (`M7`).

- **R5 — Cross-OS LF/BOM Normalization, Fixed-Timestep Manifest Browser Loops & Documentation (`M5`, `M6`, `m2`, `m3`, `m4`, `Nit`):**
  - Both C# and TS (Path A & Path B) strip UTF-8 BOM and normalize `\r\n -> \n` before JSON parse and provenance SHA-256 hashing (`M5`, `m2`); remove the `PB-03` CRLF test workaround.
  - Both Three.js browser `main.ts` files load `prototype.manifest.json` first to resolve assets/rules/IR dynamically (`m4`) and step simulation via a `tickRateHz` fixed-timestep accumulator (`M6`).
  - Explicitly document v1 `TriggerBox` persistence-only scope (`m3`) and correct Plan 0368's `check_csharp_rules.cmake` file-count phrasing (`Nit`).

- **R6 — Deterministic Regression Suite (`PB-14`–`PB-21` + Tightened `PB-01`–`PB-13`):**
  - `PB-14`: Path B `PulseCorridorModule` driven directly via `OnStart` + 1800× `OnFixedTick` + `OnShutdown` across all 4 policies (`SweepAlt` 11/11 cleared, 211 score) + real `dotnet run` of both `PulseCorridor.Launcher` and `BeaconRelay.Launcher` executables (`B1`, `M9`).
  - `PB-15`: `verify-parity --prototype` rejects missing policy subsets (`1/4`), stale `behavior_ir.json`, and 13-tick intermediate `initialDelayTicks` / `spawnY` drift via `rollingDigest` (`B2`, `B3`).
  - `PB-16`: Rotated+scaled parent hierarchies (`Y=90°, scale=[2,1,3]`), glTF `matrix` nodes, `-0.00005` precision boundary, and ±90° YXZ gimbal lock (`pitch=±90°, yaw=58°/59°/-123°`) match reference matrices to `< 1e-3 deg` / `0`-tick parity (`B4`, `M3`, `m1`).
  - `PB-17`: Multi-primitive glTF fails closed with `PB_UNSUPPORTED_MULTI_PRIMITIVE` (`M1`).
  - `PB-18`: Safe-integer domain rejects `2^53` and `2^63-10` in codec and clamps/rejects overflow safely without wraparound (`M4`).
  - `PB-19`: Path A (`BeaconRelay`) and Path B (`PulseCorridor`) cross-recognize LF, CRLF, and UTF-8 BOM inputs without test workarounds (`M5`, `m2`).
  - `PB-20`: Overwrite backup-swap preserves/restores clean target and leaves zero staging/backup debris (`M7`).
  - `PB-21`: Full 28-file generated `PulseCorridor` manifest matches committed `examples/csharp/PulseCorridor/` cleanly (`PB-09` strengthened) and `--gltf-importer` external `.bin` staging unit check (`M2`, `M8`).

## Architectural Impact

**Yes** — recorded in [ADR 0402](../adr/0402-prototype-bridge-host-execution-rolling-parity-and-contract-hardening.md) (`Proposed`, amending ADR 0399 D2/D3 and ADR 0400 D1/D3). Formalizes standalone `Launcher` generation, per-tick rolling parity digests + live provenance checks, safe-integer domain (`±(2^53 - 1)`), multi-primitive fail-closed guard, and opt-in native glTF verification semantics.

## Testing & Verification Plan

1. `Atlantis.PrototypeBridge.Tests` (`PB-01`–`PB-21`), `Atlantis.Rules.Tests`, `Atlantis.Experiment.Tests`, `Atlantis.Playtest.Tests`, `Atlantis.WebExport.Tests`, `self_test.py --fast-ci`, and `ablation_self_test.py` pass 100%.
2. `npm.cmd ci`, `tsc --noEmit`, `export-traces` in both `BeaconRelay` and `PulseCorridor`, plus `dotnet run` on both generated `Launcher` executables and `verify-parity --prototype` pass with `0` divergent ticks.
3. `atlantis_project.exe build` succeeds on both `BeaconRelay` and `PulseCorridor` (now building real `Exe` launchers + `GameLogic.dll` + cooked assets), and `atlantis_runtime --headless` renders `PulseCorridor` with `VVL = 0`.
4. `check_csharp_rules.cmake`, `check_editor_app_packages.cmake`, `atlantis_runtime --gate --applies` (`{"applies":false,"matched":[]}`), `git diff --check`, and Markdown link checks pass.
