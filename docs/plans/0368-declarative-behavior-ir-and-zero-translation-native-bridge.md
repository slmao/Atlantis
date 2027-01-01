# Plan 0368: Cross-Engine Declarative Behavior IR & Zero-Translation Three.js-to-Atlantis Native Execution (Path B)

- **Spec:** [Spec 0368](../specs/0368-declarative-behavior-ir-and-zero-translation-native-bridge.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by slmao (Spec 0368, Plan 0368, ADR 0400)

## Objective

Implement Path B per [Spec 0368](../specs/0368-declarative-behavior-ir-and-zero-translation-native-bridge.md) and [ADR 0400](../adr/0400-declarative-behavior-ir-shared-runtime-and-zero-translation-bridge.md): add closed `atlantis.behavior_ir/1` models, strict codec, and deterministic executor to runtime-safe `Atlantis.Rules.Core`, pair with a matching pure-TS executor for Three.js prototypes, enable zero-translation `import-prototype` code generation in `Atlantis.PrototypeBridge`, and prove end-to-end on a brand-new declarative prototype (`PulseCorridor`) plus `PB-08`–`PB-13` tests.

## Milestones / Task Breakdown

1. **M1 — Declarative Behavior IR Contract & Runtime Executor (`R1`, `R2`):**
   - Add `BehaviorIrModels.cs`, `BehaviorIrCodec.cs` (strict `Utf8JsonReader` validation), and `BehaviorIrEngine.cs` (deterministic fixed-step executor + scene world-position loader + canonical `atlantis.parity_trace/1` emitter) to `src/csharp/Atlantis.Rules.Core/`.
   - Add matching zero-dependency pure-TS executor `examples/threejs_prototypes/shared/behavior_ir_runtime.ts`.

2. **M2 — Zero-Translation Prototype Bridge Upgrade (`R3`):**
   - Update `PrototypeManifestModels.cs` so `"behaviorIr"` accepts either `null` (Path A) or a validated relative path string (Path B, making `simulationEntry` optional when `behaviorIr` is set; non-string non-null values still fail with `PB_UNSUPPORTED_BEHAVIOR_IR`).
   - Update `PrototypeProjectScaffolder.cs` to validate `behavior_ir.json` + entity/policy bindings, copy `gameplay/behavior/behavior_ir.json` verbatim, emit `Atlantis.Engine.TriggerBox` entries in `atlantis.scene_components/1`, and generate complete zero-edit `<Name>Simulation.cs` + `<Name>Module.cs` wired directly to `BehaviorIrEngine` (with unique `<Name>.GameLogic.csproj` and zero authoring refs).

3. **M3 — Declarative Three.js Prototype `PulseCorridor` (`R4`):**
   - Create `examples/threejs_prototypes/PulseCorridor/` (`package.json`, pinned `package-lock.json`, `.gitignore`, `tsconfig.json`, `index.html`, `src/browser/main.ts`, `src/export_golden_traces.ts`, Khronos-valid `assets/pulse_corridor.gltf`, `prototype.manifest.json`, `gameplay/schedules/baseline.schedule.json`, `gameplay/protection/baseline.protection.json`, `gameplay/behavior/behavior_ir.json`, and 4-policy `golden_traces/*.trace.json`) using only the shared `behavior_ir_runtime.ts` (zero custom simulation logic).

4. **M4 — Zero-Edit Native Migration `examples/csharp/PulseCorridor/` (`R4`):**
   - Run `Atlantis.Experiment.Cli import-prototype` on `examples/threejs_prototypes/PulseCorridor/` to generate `examples/csharp/PulseCorridor/`.
   - Make **zero manual edits** to generated C# code; verify `verify-parity` (4/4 policies `0`-tick divergence), `atlantis_project build` (asset cook + `PulseCorridor.GameLogic.dll` + `TriggerBox` component validation), and `atlantis_runtime --headless` (`VVL = 0`).

5. **M5 — Deterministic Tests (`PB-08`–`PB-13`) & Full Verification (`R5`):**
   - Extend `tests/csharp/Atlantis.PrototypeBridge.Tests/` (`Atlantis.PrototypeBridge.Tests.csproj`, `Program.cs`) with `PB-08`–`PB-13` and update `tests/csharp/CMakeLists.txt` CTest args/deps.
   - Run full verification checklist, update `docs/specs/README.md`, and open review-ready PR.

## Files / Modules Touched (expected)

- **New:**
  - `docs/specs/0368-declarative-behavior-ir-and-zero-translation-native-bridge.md`
  - `docs/plans/0368-declarative-behavior-ir-and-zero-translation-native-bridge.md`
  - `docs/adr/0400-declarative-behavior-ir-shared-runtime-and-zero-translation-bridge.md`
  - `src/csharp/Atlantis.Rules.Core/BehaviorIrModels.cs`
  - `src/csharp/Atlantis.Rules.Core/BehaviorIrCodec.cs`
  - `src/csharp/Atlantis.Rules.Core/BehaviorIrEngine.cs`
  - `examples/threejs_prototypes/shared/behavior_ir_runtime.ts`
  - `examples/threejs_prototypes/PulseCorridor/` (`package.json`, `package-lock.json`, `.gitignore`, `tsconfig.json`, `index.html`, `prototype.manifest.json`, `assets/pulse_corridor.gltf`, `gameplay/schedules/baseline.schedule.json`, `gameplay/protection/baseline.protection.json`, `gameplay/behavior/behavior_ir.json`, `src/browser/main.ts`, `src/export_golden_traces.ts`, `golden_traces/*.trace.json`)
  - `examples/csharp/PulseCorridor/` (zero-edit output of `import-prototype`: `atlantis.project.json`, `assets/*`, `gameplay/*`, `src/GameLogic/PulseCorridor.GameLogic.csproj`, `PulseCorridorSimulation.cs`, `PulseCorridorModule.cs`)
- **Modified:**
  - `docs/specs/README.md`
  - `src/csharp/Atlantis.PrototypeBridge/PrototypeManifestModels.cs`
  - `src/csharp/Atlantis.PrototypeBridge/PrototypeProjectScaffolder.cs`
  - `tests/csharp/Atlantis.PrototypeBridge.Tests/Atlantis.PrototypeBridge.Tests.csproj`
  - `tests/csharp/Atlantis.PrototypeBridge.Tests/Program.cs`
  - `tests/csharp/CMakeLists.txt`

## Sequencing & Dependencies

`M1` (`BehaviorIr*` in `Atlantis.Rules.Core` + shared TS runtime) → `M2` (`Atlantis.PrototypeBridge` Path B support) → `M3` (`PulseCorridor` declarative Three.js prototype + golden traces) → `M4` (zero-edit `import-prototype` → `examples/csharp/PulseCorridor/` + native Vulkan check) → `M5` (`PB-08`–`PB-13` + full regression + PR).

## Verification Checklist

- [x] Unit / integration tests: `Atlantis.PrototypeBridge.Tests` passes `PB-01`–`PB-13` (`0.89 s`; 4×1800 ticks in `3 ms`), plus `Atlantis.Experiment.Tests` (`EX-01`–`EX-07`), `Atlantis.Rules.Tests` (`31` checks), `Atlantis.Playtest.Tests` (`76` checks), `Atlantis.WebExport.Tests` (`133` checks), `self_test.py --fast-ci` (`15.01 s`), and `ablation_self_test.py` (`13.82 s`) pass 100%.
- [x] Three.js prototype & glTF validation: `npm.cmd ci`, `tsc --noEmit`, `export-traces` in `PulseCorridor`, `verify-parity` (4/4 policies `0`-tick PASS on zero-edit native output), and Khronos `gltf-validator@2.0.0-dev.3.10` (`0` errors, `0` warnings on both `pulse_corridor.gltf` and WebExported `scene.gltf`) pass.
- [x] Headless native execution & Vulkan Validation Layers: `examples/csharp/PulseCorridor/` builds cleanly via `atlantis_project build` (`12` cooked assets, validating `Atlantis.Engine.TriggerBox` components) and renders `1280×720` (`7` draw items) on `atlantis_runtime --headless` with `VVL = 0`.
- [x] Performance gate: `atlantis_runtime --gate --applies` confirms `{"applies":false,"matched":[]}`.
- [x] Governance & hygiene: `tests/csharp/check_csharp_rules.cmake` (`73` project/props files post-restore, `55` tracked in clean tree; `234` files), `cmake/check_editor_app_packages.cmake`, `git diff --check`, and Markdown relative link checks pass with 0 errors.

## Rollback Plan

Revert the PR cleanly; all Path B additions are additive behind `"behaviorIr": "<path>"`, leaving Path A (`"behaviorIr": null`) and all existing engine/C#/benchmark subsystems completely unaffected.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Delta: zero C++ engine/renderer/shader/C ABI/NuGet changes, so image-regression goldens and `--gate` performance sampling are N/A (verified by `--gate --applies`), while headless `atlantis_runtime` + `VVL = 0` is verified on the zero-edit `PulseCorridor` native project.
