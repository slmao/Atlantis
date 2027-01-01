# Spec 0367: Three.js Prototype-to-Atlantis Native Bridge & Multi-Policy Parity Gate (Path A)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0367](../plans/0367-threejs-prototype-to-atlantis-native-bridge-and-parity-gate.md)
- **Approval:** Approved by human reviewer (slmao, 2027-01-01), authorizing implementation through verification and review-ready PR
- **Related ADR(s):** [ADR 0399](../adr/0399-threejs-prototype-contract-native-bridge-and-parity-trace-gate.md) (Accepted), [ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) (Accepted), [ADR 0381](../adr/0381-web-exporter-authoring-boundary-intent-import-and-fast-ci-profile.md) (Accepted), [ADR 0385](../adr/0385-shared-rules-core-multi-game-discovery-and-authoring-diagnostics.md) (Accepted)

## Summary

Deliver **Path A** for migrating fast **Three.js** game prototypes into native **Atlantis** C#/Vulkan projects: define a strict prototype bundle contract (`atlantis.threejs_prototype/1`) and multi-policy golden trace protocol (`atlantis.parity_trace/1`), add a zero-NuGet managed bridge library (`src/csharp/Atlantis.PrototypeBridge/`) with `Atlantis.Experiment.Cli` commands (`import-prototype`, `verify-parity`), and prove the full workflow end-to-end with a fresh Three.js-first playable prototype (`examples/threejs_prototypes/BeaconRelay/`) migrated into a native Atlantis project (`examples/csharp/BeaconRelay/`) that passes 0-tick multi-policy parity, full P0–P2 authoring/playtest/web-export tooling, and native Vulkan execution (`VVL = 0`) — with zero C++ engine, shader, C ABI, or NuGet changes.

## Motivation / Problem Statement

Atlantis currently supports exporting Atlantis projects to Three.js for browser review (`export-web`) and importing limited spatial intent back (`import-web-intent`), plus importing standalone glTF 2.0 assets (`atlantis_gltf_importer`). However, teams prototyping new gameplay quickly in Three.js have no deterministic pipeline to ingest their glTF scene, entity GUID bindings, rules/protection policies, and project scaffold into a native Atlantis C# project, nor an automated equivalence gate verifying that an AI-ported C# simulation matches the Three.js prototype tick-for-tick before entering native Vulkan production.

## Goals

- Standardize a constrained Three.js prototype bundle contract (`atlantis.threejs_prototype/1`) pairing Khronos-valid glTF 2.0 assets, `Atlantis.Rules.Core` schedule/protection documents, deterministic entity GUID bindings, pure-logic `simulation.ts`, and multi-policy golden traces (`atlantis.parity_trace/1`), with a reserved `behaviorIr` slot for future Path B declarative IR.
- Implement `Atlantis.PrototypeBridge` (`src/csharp/Atlantis.PrototypeBridge/`) and CLI subcommands `import-prototype` and `verify-parity` on `Atlantis.Experiment.Cli`, reusing existing `atlantis_gltf_importer`, `Atlantis.Rules.Core`, `Atlantis.Experiment.Authoring`, and `Atlantis.WebExport.Authoring`.
- Prove end-to-end migration on a brand-new Three.js-first playable prototype (`BeaconRelay`): Three.js browser run & Node trace export → automated native scaffold → AI-ported `BeaconRelaySimulation.cs` / `BeaconRelayModule.cs` → `0`-tick parity PASS across 4 policies → `ExperimentWorkspace` / `playtest` / `export-web` compatibility → native Vulkan headless execution (`VVL = 0`).

## Non-Goals

- Arbitrary JS/TS-to-C# transpilation or embedding a JS/TS runtime inside Atlantis native or managed gameplay assemblies (Path A ports pure-logic `simulation.ts` to C# and verifies equivalence via `verify-parity`).
- Declarative cross-engine Physics3D (Jolt), DOM/Canvas UI, or VFX migration (deferred to future Path B IR Spec).
- Any edits to C++ `src/` (RHI, Vulkan, RenderGraph, Renderer, Runtime, C ABI), `shaders/`, `src/editor_app/`, `NuGet.config`, `packages.lock.json`, or `benchmarks/p0c_tidefront/tasks/official_30_rounds.json`.

## Requirements

### Functional

- **R1 — Three.js Prototype Bundle Contract (`atlantis.threejs_prototype/1`):**
  - `prototype.manifest.json` decoded with strict `Utf8JsonReader` (rejecting unknown fields, duplicate keys, trailing tokens, rooted/`..` traversal paths, and non-GUID identifiers):
    - `schema` (`"atlantis.threejs_prototype/1"`), `name` (valid C# identifier slug), `tickRateHz` (`> 0`), `totalTicks` (`> 0`).
    - `scene`: `{ "gltfPath", "entrySceneGuid", "activeCameraNode" }`.
    - `entityBindings`: bijective 1:1 list of `{ "nodeName", "entityGuid", "role" }` covering every protected and writable entity declared in `protectionPath`.
    - `rules`: `{ "schedulePath", "protectionPath" }` strictly validated via `Atlantis.Rules.Core.RuleDocumentCodec`.
    - `policies`: non-empty unique list of policy names + `goldenTraceDir` containing `<policy>.trace.json` for every policy.
    - `simulationEntry`: relative path to pure-logic TS simulation module (`src/sim/simulation.ts`).
    - `behaviorIr`: optional, MUST be omitted or `null` in Path A (non-null fails closed with `PB_UNSUPPORTED_BEHAVIOR_IR`).

- **R2 — Multi-Policy Golden Trace Protocol (`atlantis.parity_trace/1`):**
  - Strict JSON schema emitted by both Three.js headless runner and migrated native C# simulation: `schema` (`"atlantis.parity_trace/1"`), `prototypeName`, `policy`, `tickRateHz`, `totalTicks`, `seed`, provenance digests (`scheduleSha256`, `protectionSha256`, `sceneSha256`), ordered strictly increasing `checkpoints` (`tick`, `stateDigest`, integer `counters`, sorted `entities[{entityGuid, position, active}]`), and `finalDigest` (SHA-256 over canonical checkpoint sequence).

- **R3 — Managed Prototype Bridge (`Atlantis.PrototypeBridge`) & CLI Commands (`Atlantis.Experiment.Cli`):**
  - Pure-managed zero-NuGet library (`src/csharp/Atlantis.PrototypeBridge/`) depending only on `Atlantis.Gameplay`, `Atlantis.Rules.Core`, `Atlantis.Experiment.Authoring`, and `Atlantis.WebExport.Authoring` (zero `Atlantis.Engine` dependency; `Atlantis.PrototypeBridge.dll` added to `ExperimentWorkspace.ForbiddenPublishedBinaries`).
  - `Atlantis.Experiment.Cli import-prototype --prototype <dir> --out <dir> [--gltf-importer <exe>] [--overwrite] [--json]`:
    - Validates manifest, glTF 2.0 scene/buffers, rules/protection JSON, and all golden traces before writing (atomic staging; refuses existing `--out` without `--overwrite`).
    - Invokes native `atlantis_gltf_importer` when `--gltf-importer` is supplied, or uses pure-managed glTF ingestion (`GltfImportAssetCodec` / `GltfTransformMath`) to emit deterministic `assets/asset_catalog.txt`, meshes, and `assets/scenes/<slug>_level.scene.txt` preserving parent hierarchy, TRS, camera, light, and bound `EntityGuid`s.
    - Emits `atlantis.project.json`, `gameplay/schedules/baseline.schedule.json`, `gameplay/protection/baseline.protection.json`, `gameplay/scenes/<entrySceneGuid>.components.json`, `gameplay/parity/entity_map.json`, `gameplay/parity/golden_traces/*.trace.json`, and buildable C# scaffold (`src/GameLogic/GameLogic.csproj` referencing only `Atlantis.Gameplay`, `Atlantis.Engine`, and `Atlantis.Rules.Core` — zero `*.Authoring` or `Atlantis.PrototypeBridge` refs — plus `<Name>Simulation.cs` and `<Name>Module.cs` implementing `IGameModule`).
    - Repeated runs on identical inputs produce byte-identical outputs.
  - `Atlantis.Experiment.Cli verify-parity --golden-dir <dir> --candidate-dir <dir> [--epsilon 0.0001] [--json]` (also accepting `--prototype <dir>`):
    - Verifies exact 1:1 policy coverage, tick rate/count/seed, provenance digests (`scheduleSha256`, `protectionSha256`), per-checkpoint integer counters, entity active flags, entity positions within `epsilon`, `stateDigest`, and `finalDigest`.
    - Exits `0` (`verdict: "PASS"`, `divergentTicks: 0`) on full match; exits `1` (`verdict: "FAIL"`) pinpointing exact `firstDivergence { policy, tick, field, entityGuid?, expected, actual }` on first mismatch; exits `2` on usage error.

- **R4 — Three.js-First Reference Prototype & Migrated Native Project (`BeaconRelay`):**
  - **Three.js prototype (`examples/threejs_prototypes/BeaconRelay/`):** Browser-playable 3D spatial relay-defense prototype with pinned `package-lock.json` (`three`, `typescript`), Khronos-valid `assets/beacon_relay.gltf` (parented relay core + locked shield towers + writable booster pylons with PBR & HDR `KHR_materials_emissive_strength`), `prototype.manifest.json`, `baseline.schedule.json`, `baseline.protection.json`, pure deterministic `src/sim/simulation.ts` (60 Hz, 1800 ticks, world-position-driven pylon boost), and headless `src/export_golden_traces.ts` emitting 4 policies (`NoOp`, `BoostNorth`, `BoostSouth`, `AlternatingPulse`).
  - **Migrated native project (`examples/csharp/BeaconRelay/`):** Scaffolded via `import-prototype`, with ported `BeaconRelaySimulation.cs` and `BeaconRelayModule.cs` (`IGameModule`), achieving `0`-tick divergence across all 4 policies via `verify-parity`, working with `ExperimentWorkspace` (`init`/`diagnose`/`playtest`/`export-web`), and cooking/running cleanly on `atlantis_runtime --headless` (`VVL = 0`).

- **R5 — Deterministic Test Suite (`tests/csharp/Atlantis.PrototypeBridge.Tests/`, `PB-01`–`PB-07`):**
  - Registered under CTest label `csharp` (`csharp: prototype-bridge`), GPU-free & Node-free core: codec rejection (`PB-01`), deterministic scaffolding & overwrite guard (`PB-02`), `BeaconRelay` 4-policy 0-tick parity (`PB-03`), parity fault injection & first-divergence localization (`PB-04`), P0–P2 `ExperimentWorkspace`/`playtest`/`export-web` interoperability (`PB-05`), `ForbiddenPublishedBinaries` + zero-Authoring `GameLogic` assembly boundary (`PB-06`), and CLI exit-code round-trip (`PB-07`).

### Non-functional

- **Performance:** `Atlantis.PrototypeBridge.Tests` completes in `< 15 s` on CPU; `import-prototype` and `verify-parity` complete in `< 2 s` per prototype.
- **Determinism:** Identical prototype bundles produce byte-identical scaffolded files and SHA-256 parity digests across Windows and Linux x64.
- **Portability:** Pure `.NET 10` (`net10.0`), zero OS-specific APIs, runs identically on Windows and Linux headless CI.

## Proposed Design

`Atlantis.PrototypeBridge` owns four focused units: `PrototypeManifestModels.cs` (strict `atlantis.threejs_prototype/1` and `atlantis.parity_trace/1` records + `Utf8JsonReader` codecs), `PrototypeSceneIngestor.cs` (glTF 2.0 ingestion via optional `atlantis_gltf_importer` or pure-managed `GltfImportAssetCodec` + deterministic `EntityGuid` binding), `PrototypeProjectScaffolder.cs` (atomic staging of `atlantis.project.json`, rules, golden traces, and `GameLogic` C# scaffold), and `ParityGateVerifier.cs` (multi-policy trace comparator with first-divergence reporting). `Atlantis.Experiment.Cli` exposes `import-prototype` and `verify-parity` over the same JSON result envelope used by all P0–P2 commands.

## Architectural Impact

**Yes** — recorded in [ADR 0399](../adr/0399-threejs-prototype-contract-native-bridge-and-parity-trace-gate.md) (`Accepted`). Introduces the `atlantis.threejs_prototype/1` and `atlantis.parity_trace/1` contracts and the new pure-managed, authoring-only library `Atlantis.PrototypeBridge` quarantined from runtime/game outputs via `ForbiddenPublishedBinaries`.

## Alternatives Considered

- **Embed a JS/TS runtime or auto-transpile arbitrary Three.js code:** Rejected for Path A — violates ADR 0362 D2/D5, cannot preserve zero-alloc C# ECS semantics, and creates high maintenance risk before proving real workflow demand.
- **Place bridge logic only in Python benchmark scripts under `benchmarks/`:** Rejected — would require rewriting into `src/csharp/` when Path B declarative IR extends the same manifest and importer.

## Testing & Verification Plan

1. `dotnet run --project tests/csharp/Atlantis.PrototypeBridge.Tests/Atlantis.PrototypeBridge.Tests.csproj -c Release` passes `PB-01`–`PB-07`.
2. `npm.cmd ci`, `npm.cmd run typecheck`, and `npx.cmd tsx` / `node --experimental-strip-types` trace export in `examples/threejs_prototypes/BeaconRelay/` regenerate golden traces matching `examples/csharp/BeaconRelay/` (`verify-parity` 4/4 policies `PASS`), and Khronos `gltf-validator` reports 0 errors on `beacon_relay.gltf`.
3. Existing C# authoring/rules/playtest/webexport suites (`EX-*`, `RC-*`, `PT-*`, `WE-*`) and P0-C/P2-C self-tests pass without regression.
4. Native headless check: `examples/csharp/BeaconRelay/` builds and runs on `atlantis_runtime --headless` with `VVL = 0`.
5. Governance checks: `check_csharp_rules.cmake`, `check_editor_app_packages.cmake`, `atlantis_runtime --gate --applies` (`{"applies":false,"matched":[]}`), `git diff --check`, and Markdown relative link checks pass.

## Risks & Open Questions

- **Floating-point tolerance across V8 (JS `number`/FP64) and C# (`float`/`double`):** Mitigated by computing simulation math in deterministic `double` (or quantized fixed-point/rounded checkpoints) and verifying entity positions within explicit `--epsilon` (`1e-4`) alongside exact integer gameplay counters.

## Out of Scope / Future Work

- **Path B (Declarative Cross-Engine Behavior IR):** Extending `prototype.manifest.json`'s reserved `behaviorIr` field with declarative Jolt Physics3D bodies/triggers, input bindings, state machines, and UI schemas so prototypes inside that IR run natively in Atlantis with zero manual/AI code translation while reusing `import-prototype` and `verify-parity`.
