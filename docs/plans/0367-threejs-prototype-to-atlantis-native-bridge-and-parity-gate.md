# Plan 0367: Three.js Prototype-to-Atlantis Native Bridge & Multi-Policy Parity Gate (Path A)

- **Spec:** [Spec 0367](../specs/0367-threejs-prototype-to-atlantis-native-bridge-and-parity-gate.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by human reviewer (slmao, 2027-01-01) alongside Spec 0367 and ADR 0399, authorizing implementation through verification and review-ready PR

## Objective

Implement Path A per [Spec 0367](../specs/0367-threejs-prototype-to-atlantis-native-bridge-and-parity-gate.md) and [ADR 0399](../adr/0399-threejs-prototype-contract-native-bridge-and-parity-trace-gate.md): add `Atlantis.PrototypeBridge` + `Atlantis.Experiment.Cli` commands (`import-prototype`, `verify-parity`), ship a fresh Three.js-first playable prototype (`BeaconRelay`) and its verified migrated native Atlantis C# project, and wire `Atlantis.PrototypeBridge.Tests` (`PB-01`–`PB-07`) into CMake/CTest.

## Milestones / Task Breakdown

1. **M1 — Contracts & Strict Codecs (`R1`, `R2`):**
   - Create `src/csharp/Atlantis.PrototypeBridge/Atlantis.PrototypeBridge.csproj` (zero-NuGet, `net10.0`, referencing `Atlantis.Gameplay`, `Atlantis.Rules.Core`, `Atlantis.Experiment.Authoring`, `Atlantis.WebExport.Authoring`).
   - Add `PrototypeManifestModels.cs` implementing strict `Utf8JsonReader` codecs for `atlantis.threejs_prototype/1` and `atlantis.parity_trace/1` (unknown-field, duplicate-key, trailing-token, path-traversal, GUID-binding, and non-null `behaviorIr` guards).
   - Register `Atlantis.PrototypeBridge.dll` in `ExperimentWorkspace.ForbiddenPublishedBinaries` and wire `atlantis_csharp_prototype_bridge` into `src/csharp/CMakeLists.txt`.

2. **M2 — Scene Ingestor, Native Project Scaffolder & Parity Gate (`R3`):**
   - Add `PrototypeSceneIngestor.cs` (supports optional native `atlantis_gltf_importer` subprocess + pure-managed glTF 2.0 ingestion via `GltfImportAssetCodec`/`GltfTransformMath` emitting deterministic `asset_catalog.txt`, meshes, `.scene.txt`, and `entity_map.json`).
   - Add `PrototypeProjectScaffolder.cs` (atomic staging of `atlantis.project.json`, validated `baseline.schedule.json`/`baseline.protection.json`, golden traces, and buildable `GameLogic.csproj` / `<Name>Simulation.cs` / `<Name>Module.cs` scaffold with zero authoring/bridge refs).
   - Add `ParityGateVerifier.cs` (multi-policy `atlantis.parity_trace/1` comparator reporting `0`-tick PASS or exact `firstDivergence`).
   - Expose `import-prototype` and `verify-parity` in `src/csharp/Atlantis.Experiment.Cli/Program.cs` and reference `Atlantis.PrototypeBridge` from `Atlantis.Experiment.Cli.csproj`.

3. **M3 — Three.js-First Reference Prototype `BeaconRelay` (`R4`):**
   - Create `examples/threejs_prototypes/BeaconRelay/` (`package.json`, pinned `package-lock.json`, `.gitignore`, `tsconfig.json`, `index.html`, `src/browser/main.ts`, `assets/beacon_relay.gltf`, `prototype.manifest.json`, `gameplay/schedules/baseline.schedule.json`, `gameplay/protection/baseline.protection.json`, `src/sim/simulation.ts`, `src/export_golden_traces.ts`, and generated `golden_traces/*.trace.json` across 4 policies).

4. **M4 — Migrated Native Atlantis Project `examples/csharp/BeaconRelay/` (`R4`):**
   - Run `Atlantis.Experiment.Cli import-prototype` on `examples/threejs_prototypes/BeaconRelay/` to scaffold `examples/csharp/BeaconRelay/`.
   - Port `src/sim/simulation.ts` cleanly into `examples/csharp/BeaconRelay/src/GameLogic/BeaconRelaySimulation.cs` and wire `BeaconRelayModule.cs` (`IGameModule`), then verify `0`-tick divergence via `verify-parity` and verify `atlantis_runtime --headless` (`VVL = 0`).

5. **M5 — Deterministic Test Suite (`PB-01`–`PB-07`) & Verification (`R5`):**
   - Create `tests/csharp/Atlantis.PrototypeBridge.Tests/` (`Atlantis.PrototypeBridge.Tests.csproj`, `Program.cs`) covering `PB-01`–`PB-07` and register `csharp: prototype-bridge` in `tests/csharp/CMakeLists.txt`.
   - Execute full verification checklist, update `docs/specs/README.md`, and open review-ready PR.

## Files / Modules Touched (expected)

- **New:**
  - `docs/specs/0367-threejs-prototype-to-atlantis-native-bridge-and-parity-gate.md`
  - `docs/plans/0367-threejs-prototype-to-atlantis-native-bridge-and-parity-gate.md`
  - `docs/adr/0399-threejs-prototype-contract-native-bridge-and-parity-trace-gate.md`
  - `src/csharp/Atlantis.PrototypeBridge/Atlantis.PrototypeBridge.csproj`
  - `src/csharp/Atlantis.PrototypeBridge/PrototypeManifestModels.cs`
  - `src/csharp/Atlantis.PrototypeBridge/PrototypeSceneIngestor.cs`
  - `src/csharp/Atlantis.PrototypeBridge/PrototypeProjectScaffolder.cs`
  - `src/csharp/Atlantis.PrototypeBridge/ParityGateVerifier.cs`
  - `examples/threejs_prototypes/BeaconRelay/` (`package.json`, `package-lock.json`, `.gitignore`, `tsconfig.json`, `index.html`, `prototype.manifest.json`, `assets/beacon_relay.gltf`, `gameplay/schedules/baseline.schedule.json`, `gameplay/protection/baseline.protection.json`, `src/sim/simulation.ts`, `src/browser/main.ts`, `src/export_golden_traces.ts`, `golden_traces/*.trace.json`)
  - `examples/csharp/BeaconRelay/` (imported native project: `atlantis.project.json`, `assets/*`, `gameplay/*`, `src/GameLogic/BeaconRelay.GameLogic.csproj`, `BeaconRelaySimulation.cs`, `BeaconRelayModule.cs`)
  - `tests/csharp/Atlantis.PrototypeBridge.Tests/Atlantis.PrototypeBridge.Tests.csproj`
  - `tests/csharp/Atlantis.PrototypeBridge.Tests/Program.cs`
- **Modified:**
  - `docs/specs/README.md`
  - `src/csharp/CMakeLists.txt`
  - `src/csharp/Atlantis.Experiment.Authoring/ExperimentWorkspace.cs` (`ForbiddenPublishedBinaries` entry only)
  - `src/csharp/Atlantis.Experiment.Cli/Atlantis.Experiment.Cli.csproj`
  - `src/csharp/Atlantis.Experiment.Cli/Program.cs`
  - `tests/csharp/CMakeLists.txt`

## Sequencing & Dependencies

`M1` (contracts + CMake/quarantine wiring) → `M2` (ingestor + scaffolder + parity gate + CLI) → `M3` (`BeaconRelay` Three.js prototype + golden traces) → `M4` (migrate `examples/csharp/BeaconRelay/` + port `BeaconRelaySimulation.cs` + headless Vulkan verify) → `M5` (`PB-01`–`PB-07` tests + regression + PR).

## Verification Checklist

- [x] Unit / integration tests: `Atlantis.PrototypeBridge.Tests` passes `PB-01`–`PB-07` (`1.05 s`), and existing `Atlantis.Experiment.Tests` (`EX-01`–`EX-07`), `Atlantis.Rules.Tests` (`31` checks), `Atlantis.Playtest.Tests` (`76` checks), `Atlantis.WebExport.Tests` (`133` checks), `ablation_self_test.py`, and `self_test.py --fast-ci` pass 100%.
- [x] Three.js prototype & glTF validation: `npm.cmd ci`, `tsc --noEmit`, `export_golden_traces.ts`, `verify-parity` (4/4 policies `0`-tick divergence), and Khronos `gltf-validator@2.0.0-dev.3.10` (`0` errors, `0` warnings on both `beacon_relay.gltf` and WebExported `scene.gltf`) pass.
- [x] Headless native execution & Vulkan Validation Layers: `examples/csharp/BeaconRelay/` builds cleanly via `atlantis_project build` (`10` cooked assets) and renders `1280×720` (`6` draw items) on `atlantis_runtime --headless` with `VVL = 0`.
- [x] Performance gate: `atlantis_runtime --gate --applies` confirms `{"applies":false,"matched":[]}` (zero C++/shader/renderer/runtime changes).
- [x] Governance & hygiene: `tests/csharp/check_csharp_rules.cmake`, `cmake/check_editor_app_packages.cmake`, `git diff --check`, and Markdown relative link checks pass with 0 errors.

## Rollback Plan

Revert the PR cleanly; `Atlantis.PrototypeBridge`, `examples/threejs_prototypes/BeaconRelay/`, `examples/csharp/BeaconRelay/`, and `Atlantis.PrototypeBridge.Tests` are fully additive with zero impact on C++ engine modules, C# SDK, MCP, Editor App, or existing benchmarks.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Delta: zero C++ engine/renderer/shader/C ABI/NuGet changes, so image-regression goldens and `--gate` performance sampling are N/A (verified by `--gate --applies`), while headless `atlantis_runtime` + `VVL = 0` is executed on the migrated `BeaconRelay` native project.
