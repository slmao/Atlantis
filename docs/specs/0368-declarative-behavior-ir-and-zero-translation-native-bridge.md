# Spec 0368: Cross-Engine Declarative Behavior IR & Zero-Translation Three.js-to-Atlantis Native Execution (Path B)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0368](../plans/0368-declarative-behavior-ir-and-zero-translation-native-bridge.md)
- **Approval:** Approved by slmao (joint review of Spec 0368, Plan 0368, ADR 0400)
- **Related ADR(s):** [ADR 0400](../adr/0400-declarative-behavior-ir-shared-runtime-and-zero-translation-bridge.md) (Accepted), [ADR 0399](../adr/0399-threejs-prototype-contract-native-bridge-and-parity-trace-gate.md) (Accepted), [ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) (Accepted), [ADR 0385](../adr/0385-shared-rules-core-multi-game-discovery-and-authoring-diagnostics.md) (Accepted)

## Summary

Deliver **Path B** on top of [Spec 0367](0367-threejs-prototype-to-atlantis-native-bridge-and-parity-gate.md): activate the reserved `behaviorIr` slot in `atlantis.threejs_prototype/1` with a strict declarative gameplay behavior IR (`atlantis.behavior_ir/1`), add a shared zero-NuGet runtime executor (`BehaviorIrCodec` + `BehaviorIrEngine`) inside runtime-safe `Atlantis.Rules.Core` paired with a matching pure-TypeScript Three.js executor (`examples/threejs_prototypes/shared/behavior_ir_runtime.ts`), and upgrade `Atlantis.PrototypeBridge` (`import-prototype`) so prototypes authored within `atlantis.behavior_ir/1` convert directly into runnable native Atlantis C#/Vulkan projects with **zero manual or AI code translation** — verified end-to-end on a brand-new declarative Three.js prototype (`PulseCorridor`) achieving `0`-tick parity across 4 policies and `VVL = 0` headless Vulkan execution, with zero C++, shader, C ABI, or NuGet changes.

## Motivation / Problem Statement

Path A (Spec 0367) automated asset (glTF 2.0), hierarchy/GUID, rules/protection, project scaffolding, and multi-policy parity verification, but still required manually or AI-porting `simulation.ts` into `<Name>Simulation.cs`. For prototypes whose gameplay falls within a structured fixed-step domain (scheduled actor spawning, lane/vector movement, entity-anchored periodic emitters, player/policy abilities with cooldowns and radius effects, and spatial trigger/breach rules), requiring code translation adds latency and drift risk. A closed declarative IR executed identically on Three.js and native Atlantis eliminates translation altogether while preserving deterministic parity and Path A fallback for custom logic.

## Goals

- Define a closed, strictly validated declarative gameplay IR (`atlantis.behavior_ir/1`) covering state variables, schedule-driven actor spawning/movement, periodic turret/emitter rules, cooldown-gated input/policy actions, spatial trigger/goal rules (mapped to `Atlantis.Engine.TriggerBox` in `atlantis.scene_components/1`), and observed parity entities.
- Implement `BehaviorIrCodec` and deterministic `BehaviorIrEngine` in runtime-safe `src/csharp/Atlantis.Rules.Core/` (zero `*.Authoring`, zero `Atlantis.PrototypeBridge`, zero NuGet) alongside a bit-for-bit equivalent zero-dependency TypeScript executor (`examples/threejs_prototypes/shared/behavior_ir_runtime.ts`).
- Upgrade `Atlantis.PrototypeBridge` (`PrototypeManifestModels`, `PrototypeProjectScaffolder`) to accept `"behaviorIr": "<relative-path.json>"` in `atlantis.threejs_prototype/1`, validate all bound `EntityGuid` references, copy `behavior_ir.json`, emit `Atlantis.Engine.TriggerBox` sidecar components, and generate a complete zero-edit `<Name>Simulation.cs` + `<Name>Module.cs` executing directly on `BehaviorIrEngine` (while preserving Path A `"behaviorIr": null` 100% intact).
- Prove zero-translation migration end-to-end on a fresh Three.js-first declarative prototype (`examples/threejs_prototypes/PulseCorridor/` → `examples/csharp/PulseCorridor/`): zero edited C# lines, 4/4 policy `0`-tick `verify-parity` PASS, full `ExperimentWorkspace`/`playtest`/`export-web` compatibility, and native `atlantis_project build` + `atlantis_runtime --headless` (`VVL = 0`).

## Non-Goals

- Arbitrary Turing-complete scripting, expression `eval`, or embedding a JS/TS VM in Atlantis native or managed gameplay modules.
- Full rigid-body Jolt simulation parity in Three.js or DOM/CSS UI-to-Atlantis UI transpilation (only declarative `TriggerBox` spatial volumes and fixed-step gameplay kinematics/rules are in scope for `atlantis.behavior_ir/1`; full Jolt/UI IR remain future additive extensions).
- Any edits to C++ `src/`, `shaders/`, `src/editor_app/`, `NuGet.config`, `packages.lock.json`, or `benchmarks/p0c_tidefront/tasks/official_30_rounds.json`.

## Requirements

### Functional

- **R1 — Closed Declarative Behavior IR Contract (`atlantis.behavior_ir/1`):**
  - Decoded with strict `Utf8JsonReader` in `Atlantis.Rules.Core` (`BehaviorIrCodec`: rejects unknown fields, duplicate keys, trailing tokens, non-finite numbers, invalid GUIDs, invalid ranges, and undefined variable/action references):
    - `schema` (`"atlantis.behavior_ir/1"`), `version` (`1`), `tickRateHz` (`1..1000`), `totalTicks` (`> 0`), `checkpointIntervalTicks` (`> 0`).
    - `variables`: map of initial integer values and optional `[min, max]` clamps.
    - `actorSpawn`: `{ "spawnX", "spawnY", "laneZ": double[], "goalX", "actorHpField", "actorRewardField", "onSpawnIncrementVar", "onClearIncrementVar", "onClearAddRewardVar", "onBreachIncrementVar", "onBreachDecrementVar", "onBreachPenalty" }`.
    - `emitters`: list of periodic entity-anchored emitters (`entityGuid`, `intervalTicks`, `damage`, `preferredLanes`, optional `maxRange`).
    - `actions`: list of cooldown-gated input/policy actions (`id`, `entityGuid`, `radius`, `damage`, `cooldownTicks`, `initialDelayTicks`, `keyHint`, optional `incrementVar`).
    - `policies`: map of policy names to deterministic input drivers (`{ "mode": "none" }` | `{ "mode": "repeat", "action": "<id>" }` | `{ "mode": "alternate", "actions": ["<id>", ...] }`).
    - `triggerZones`: optional list of spatial trigger boxes (`entityGuid`, `localCenter`, `localHalfExtents`, `layerMask`, `tagId`) persisted into `atlantis.scene_components/1` as `Atlantis.Engine.TriggerBox` entries (v1 component-persistence only; breach settlement uses `actorSpawn.goalX`, with interactive trigger-event settlement deferred to `atlantis.behavior_ir/2` per [Spec 0372](0372-prototype-bridge-hardening-runtime-execution-and-parity-soundness.md)).
    - `observedEntities`: ordered list of `{ "entityGuid", "activeIfVarPositive"? }` defining `atlantis.parity_trace/1` checkpoint entity snapshots.

- **R2 — Dual-Runtime Deterministic Executors (C# `Atlantis.Rules.Core` & Three.js TS):**
  - C# `BehaviorIrEngine` (`src/csharp/Atlantis.Rules.Core/BehaviorIrEngine.cs`) and TypeScript `BehaviorIrRuntime` (`examples/threejs_prototypes/shared/behavior_ir_runtime.ts`) execute the exact same per-tick step order (spawn → policy/manual action → periodic emitters → kill/move/goal resolution → checkpoint digest) using deterministic FP64 math, reading actual scene entity world positions from `.scene.txt` / `.gltf` so scene edits directly affect simulation outcomes.
  - Both runtimes emit canonical `atlantis.parity_trace/1` traces sharing identical SHA-256 checkpoint and final digests.

- **R3 — Zero-Translation Prototype Bridge Upgrade (`Atlantis.PrototypeBridge`):**
  - Extend `atlantis.threejs_prototype/1`: `"behaviorIr"` accepts either `null`/omitted (Path A) or a validated relative path string to an `atlantis.behavior_ir/1` JSON file (Path B); non-string non-null values still fail closed with `PB_UNSUPPORTED_BEHAVIOR_IR`.
  - When `behaviorIr` is set: `simulationEntry` becomes optional; `import-prototype` validates `behavior_ir.json`, checks every referenced `entityGuid` against `entityBindings`, verifies every declared policy exists in `behavior_ir.json`, copies `gameplay/behavior/behavior_ir.json` verbatim, emits `Atlantis.Engine.TriggerBox` entries in `atlantis.scene_components/1`, and generates a complete zero-edit `<Name>Simulation.cs` + `<Name>Module.cs` calling `BehaviorIrEngine` directly (keeping zero `*.Authoring` / `Atlantis.PrototypeBridge` references in `<Name>.GameLogic.csproj`).
  - Path A (`"behaviorIr": null`, e.g. `BeaconRelay`) remains 100% backward compatible.

- **R4 — Zero-Translation Reference Prototype & Native Project (`PulseCorridor`):**
  - **Three.js prototype (`examples/threejs_prototypes/PulseCorridor/`):** Browser-playable 3D Three.js prototype driven directly by `gameplay/behavior/behavior_ir.json` + shared `behavior_ir_runtime.ts` (zero custom simulation file!), Khronos-valid `assets/pulse_corridor.gltf` (parented corridor nexus + locked pylons + writable overdrive nodes + trigger zone), `baseline.schedule.json`, `baseline.protection.json`, and 4-policy golden traces (`NoOp`, `PulseLeft`, `PulseRight`, `SweepAlt`).
  - **Zero-edit migrated native project (`examples/csharp/PulseCorridor/`):** Generated directly by `Atlantis.Experiment.Cli import-prototype` with **zero manual C# modifications**, passing `verify-parity` (4/4 policies, `0`-tick divergence), `ExperimentWorkspace`/`playtest`/`export-web`, `atlantis_project build`, and `atlantis_runtime --headless` (`VVL = 0`).

- **R5 — Deterministic Test Coverage (`PB-08`–`PB-13` in `Atlantis.PrototypeBridge.Tests`):**
  - `PB-08`: Strict `BehaviorIrCodec` rejects unknown/duplicate keys, trailing tokens, non-finite numbers, missing variable/action refs, unbound `entityGuid`s, and non-string `behaviorIr` (`PB_UNSUPPORTED_BEHAVIOR_IR`).
  - `PB-09`: `import-prototype` on `PulseCorridor` produces byte-identical output, copies `behavior_ir.json`, emits `Atlantis.Engine.TriggerBox` in `components.json`, and keeps zero `*.Authoring` / `Atlantis.PrototypeBridge` refs in `PulseCorridor.GameLogic.csproj`.
  - `PB-10`: Zero-edit execution — `PulseCorridorSimulation.RunAllPoliciesAndWriteTraces` on the unmodified generated `examples/csharp/PulseCorridor/` passes `verify-parity` (`4/4` policies, `0` divergent ticks).
  - `PB-11`: Path A regression — `BeaconRelay` (`"behaviorIr": null`) still passes `PB-01`–`PB-07` unchanged.
  - `PB-12`: Live scene-edit sensitivity & P0–P2 loop — moving a writable node in `ExperimentWorkspace` changes `BehaviorIrEngine` digests/scores deterministically, locked entities fail with `EX_LOCKED_ENTITY`, and `playtest` + `export-web` pass.
  - `PB-13`: Assembly quarantine & speed — `PulseCorridor.GameLogic` references zero `*.Authoring`/`Atlantis.PrototypeBridge` assemblies, and 4×1800-tick runs complete in `< 200 ms`.

### Non-functional

- **Performance:** `BehaviorIrEngine` executes 1800 ticks in `< 20 ms` on CPU with pre-allocated actor lists; full `PB-01`–`PB-13` suite completes in `< 10 s`.
- **Determinism:** Identical `behavior_ir.json` + schedule + scene produce bit-identical `atlantis.parity_trace/1` digests between Node.js V8 and .NET 10 on Windows and Linux x64.
- **Portability:** Pure `.NET 10` (`net10.0`), zero OS-specific or native dependencies in `Atlantis.Rules.Core` / `Atlantis.PrototypeBridge`.

## Proposed Design

Add `BehaviorIrModels.cs`, `BehaviorIrCodec.cs`, and `BehaviorIrEngine.cs` to `src/csharp/Atlantis.Rules.Core/` (already runtime-safe and referenced by `GameLogic` projects and authoring tools alike). Add a mirrored pure-TS `examples/threejs_prototypes/shared/behavior_ir_runtime.ts` consumed by declarative Three.js prototypes. Extend `Atlantis.PrototypeBridge` to detect a string `behaviorIr` path in `prototype.manifest.json`, validate cross-references, emit `Atlantis.Engine.TriggerBox` sidecar components, and emit ready-to-run `<Name>Simulation.cs` / `<Name>Module.cs` delegating directly to `BehaviorIrEngine`.

## Architectural Impact

**Yes** — recorded in [ADR 0400](../adr/0400-declarative-behavior-ir-shared-runtime-and-zero-translation-bridge.md) (`Proposed`, extending ADR 0399 D1 and ADR 0385 D1). Places the closed `atlantis.behavior_ir/1` runtime executor inside runtime-safe `Atlantis.Rules.Core` so zero-translation migrated games run natively without pulling any authoring or bridge DLLs into published runtimes.

## Alternatives Considered

- **Compile `behavior_ir.json` into bespoke generated C# source code inside `PrototypeProjectScaffolder`:** Rejected for v1 — codegen duplicates tick semantics across generator templates and complicates debugging/hot-editing of `behavior_ir.json`, whereas a tiny data-driven `BehaviorIrEngine` in `Atlantis.Rules.Core` keeps One Source of Truth and lets `ExperimentWorkspace` re-run IR edits without recompiling C#.
- **Put `BehaviorIrEngine` in `Atlantis.PrototypeBridge`:** Rejected — `Atlantis.PrototypeBridge.dll` is quarantined in `ForbiddenPublishedBinaries` and must never be referenced by `GameLogic` projects.

## Testing & Verification Plan

1. `dotnet run --project tests/csharp/Atlantis.PrototypeBridge.Tests/Atlantis.PrototypeBridge.Tests.csproj -c Release` passes `PB-01`–`PB-13`.
2. `npm.cmd ci`, `tsc --noEmit`, `export-traces` in `examples/threejs_prototypes/PulseCorridor/`, `verify-parity` (4/4 policies `0`-tick PASS on zero-edit `examples/csharp/PulseCorridor/`), and Khronos `gltf-validator` (0 errors on `pulse_corridor.gltf` and WebExported `scene.gltf`) pass.
3. Native build & headless Vulkan: `atlantis_project build` (cooking assets + compiling `PulseCorridor.GameLogic.dll` + validating `Atlantis.Engine.TriggerBox` components) and `atlantis_runtime --headless` (`VVL = 0`) pass on `examples/csharp/PulseCorridor/`.
4. Existing C# suites (`EX-*`, `RC-*`, `PT-*`, `WE-*`) and P0-C/P2-C self-tests pass without regression.
5. Governance checks: `check_csharp_rules.cmake`, `check_editor_app_packages.cmake`, `atlantis_runtime --gate --applies` (`{"applies":false,"matched":[]}`), `git diff --check`, and Markdown relative link checks pass.

## Risks & Open Questions

- **Expressiveness ceiling of closed IR:** By design, `atlantis.behavior_ir/1` covers structured fixed-step spatial/rule games; prototypes requiring bespoke physics/AI/shaders can drop seamlessly back to Path A (`"behaviorIr": null`) or extend `atlantis.behavior_ir/2` in a future reviewed Spec.

## Out of Scope / Future Work

- Declarative Jolt rigid-body impulse/collision rule hooks and declarative UI HUD bindings (`atlantis.behavior_ir/2`), and live `ExperimentWorkspace` IR-patch editing + MCP `experiment.propose_behavior` tooling.
