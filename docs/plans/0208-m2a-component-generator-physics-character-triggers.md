# Plan 0208: Pure-Value `[AtlantisComponent]` Source Generator, Deterministic Collision & Character Controller, Trigger Volumes, and M2A Broken-Bridge Prototype (M2A-2)

- **Spec:** [Spec 0208](../specs/0208-m2a-component-generator-physics-character-triggers.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0208 R1–R5 to close Milestone M2A: pure-value `[AtlantisComponent]` contract + C11 layout verification + `ComponentStore`, zero-NuGet Roslyn `Atlantis.Engine.Generators` staged in the Windows SDK, deterministic `PhysicsWorld` / `TriggerVolume` / `CharacterController` in `Atlantis.Engine`, and the standalone M2A broken-bridge prototype (`examples/csharp/RuinsPrototype/`) with bit-identical headless and live Vulkan replay verification.

## Milestones / Task Breakdown

1. **M1 — `Atlantis.Engine` Pure-Value Components & `ComponentStore` (R1):**
   - Add `src/csharp/Atlantis.Engine/Components.cs` (`[AtlantisComponent]`, `ComponentFieldKind`, `ComponentFieldDescriptor`, `ComponentLayoutDescriptor`, `ComponentLayout.ComputeC11Layout`, `ComponentLayout.VerifyLayout<T>`, `ComponentLayout.ExportGameplaySchemaJson`, and dense unmanaged `ComponentStore`).
   - Wire `ComponentStore Components { get; }` onto `IGameContext` (`Interfaces.cs`), `GameHost.cs`, and `InputReplay.cs` (`ReplayRunner.HeadlessContext`).
2. **M2 — Zero-NuGet Roslyn Source Generator & SDK Staging (R2):**
   - Add `src/csharp/Atlantis.Engine.Generators/Atlantis.Engine.Generators.csproj` and `AtlantisComponentGenerator.cs` implementing `IIncrementalGenerator` with diagnostics `ATL001`–`ATL004`, per-component `<TypeName>.AtlantisComponent.g.cs`, and assembly-level `AtlantisGeneratedComponents.g.cs`.
   - Register `atlantis_csharp_engine_generators` in `src/csharp/CMakeLists.txt`.
   - Stage `Atlantis.Engine.Generators.dll` into `sdk/dotnet/` in `cmake/AtlantisDistribution.cmake` + `cmake/stage_windows_sdk.cmake` and add `<Analyzer Include="$(MSBuildThisFileDirectory)Atlantis.Engine.Generators.dll" Condition="Exists(...)" />` to `cmake/templates/Atlantis.Sdk.props.in`.
3. **M3 — Deterministic `PhysicsWorld`, `TriggerVolume`, and `CharacterController` (R3, R4):**
   - Add `src/csharp/Atlantis.Engine/PhysicsTypes.cs`, `PhysicsWorld.cs`, and `CharacterController.cs` (static AABB colliders, slab `Raycast`, `OverlapBox`, zero-allocation `Enter`/`Stay`/`Exit` trigger evaluation, and zero-allocation kinematic capsule `CharacterController` with coyote time, jump buffer, step-up, wall slide, and checkpoint `Teleport`).
4. **M4 — M2A Broken-Bridge Prototype (`examples/csharp/RuinsPrototype/`, R5):**
   - Add standalone project `examples/csharp/RuinsPrototype/` (`atlantis.project.json`, `assets/asset_catalog.txt`, `assets/meshes/block.mesh.txt`, `assets/scenes/broken_bridge.scene.txt`, `src/GameLogic/GameLogic.csproj`, `RuinsComponents.cs`, `RuinsGameModule.cs`, `src/Launcher/Launcher.csproj`, `Program.cs`, and committed `replays/m2a_exit_gate.atlantis-replay.jsonl`).
5. **M5 — C11 Layout Test, Generator Compile Probes, Managed/Live Tests, Relocated E2E, Gate Check, and Docs:**
   - Add `tests/csharp/component_layout_c11_test.c` (pure-C11 `sizeof`/`offsetof` verification) and `tests/csharp/component_probes/` (`Probe.cs`, `run_component_probe.cmake` verifying `ATL001`–`ATL004` rejections and compiling twin).
   - Extend `tests/csharp/Atlantis.Engine.Tests/` (`Atlantis.Engine.Tests.csproj`, `Program.cs`) and `tests/csharp/CMakeLists.txt` with `components-physics`, `m2a-prototype-headless`, and `m2a-prototype-live` CTests.
   - Run full CTest suite (`ctest -L csharp`, `ctest -R "runtime_capi|project_cli|project_model"`), relocated SDK `atlantis_project test --replay --timing-json --json` on `RuinsPrototype`, `--gate --applies`, and post-implementation doc sync (`docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md`).

## Files / Modules Touched (expected)

- `src/csharp/Atlantis.Engine/Components.cs` (new — `[AtlantisComponent]`, `ComponentLayout`, `ComponentStore`, `atlantis.gameplay_schema/1`)
- `src/csharp/Atlantis.Engine/PhysicsTypes.cs`, `PhysicsWorld.cs`, `CharacterController.cs` (new — deterministic collision, raycast, triggers, character controller)
- `src/csharp/Atlantis.Engine/Interfaces.cs`, `GameHost.cs`, `InputReplay.cs` (modified — expose `ComponentStore Components` on `IGameContext`)
- `src/csharp/Atlantis.Engine.Generators/Atlantis.Engine.Generators.csproj` & `AtlantisComponentGenerator.cs` (new — zero-NuGet Roslyn `IIncrementalGenerator`)
- `src/csharp/CMakeLists.txt` (modified — declare `atlantis_csharp_engine_generators`)
- `cmake/AtlantisDistribution.cmake`, `cmake/stage_windows_sdk.cmake`, `cmake/templates/Atlantis.Sdk.props.in` (modified — stage & attach `Atlantis.Engine.Generators.dll`)
- `examples/csharp/RuinsPrototype/` (new — standalone M2A broken-bridge prototype project + committed `replays/m2a_exit_gate.atlantis-replay.jsonl`)
- `tests/csharp/component_layout_c11_test.c` (new — pure-C11 `sizeof`/`offsetof` reference test)
- `tests/csharp/component_probes/Probe.cs` & `run_component_probe.cmake` (new — `ATL001`–`ATL004` compile probes + compiling twin)
- `tests/csharp/Atlantis.Engine.Tests/Atlantis.Engine.Tests.csproj`, `Program.cs`, and `tests/csharp/CMakeLists.txt` (modified — add component/physics/M2A headless & live Vulkan tests)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to `src/runtime/`, `src/renderer/`, `src/render_graph/`, `src/rhi/`, `src/vulkan_backend/`, `src/world/`, `src/connection/`, `src/remote/`, `src/cli/`, `src/authoring/`, `src/tools/`, `src/csharp/Atlantis.Gameplay/`, or `src/csharp/Atlantis.Editor/`.

## Sequencing & Dependencies

1. M1 (`Components.cs` + `IGameContext.Components`) lands first because M2's generated code targets `ComponentLayout` and `ComponentLayoutDescriptor`.
2. M2 (`Atlantis.Engine.Generators` + SDK staging) lands before M4 so `RuinsPrototype` compiles with `[AtlantisComponent]`.
3. M3 (`PhysicsWorld`, `TriggerVolume`, `CharacterController`) lands before M4 so `RuinsPrototype` wires physics/controller/triggers.
4. M4 (`examples/csharp/RuinsPrototype/`) lands before M5's headless, live Vulkan, and relocated SDK E2E verification.

## Verification Checklist

- [ ] Pure-C11 layout cross-check (R1): `component_layout_c11_test` passes and matches C# `AtlantisLayout` + `VerifyLayout<T>` byte-for-byte.
- [ ] Source Generator compile probes (R2): `ATL001`, `ATL002` (`string` and `bool`), `ATL003`, and `ATL004` fail build with exact diagnostic IDs; compiling twin compiles cleanly and passes `VerifyAllLayouts()`.
- [ ] Managed components, physics, triggers & controller tests (R1, R3, R4): `csharp: engine components-physics` passes, including 0-byte steady-state allocation checks for `CharacterController.Step` and `PhysicsWorld.EvaluateTriggers`.
- [ ] M2A Exit-Gate headless & live Vulkan replay parity (R5): `csharp: engine m2a-prototype-headless` and `csharp: engine m2a-prototype-live` pass with `RetryCount == 1`, `CrystalsCollected == 1` (no double count), `RuinsPrototype.GameLogic` zero-P/Invoke IL audit, bit-identical transforms, and Vulkan Validation Layers clean (`VVL_HITS=0`).
- [ ] C# governance & existing suites: `ctest -L csharp` and `ctest -R "runtime_capi|project_cli|project_model"` pass 100% (`csharp: rules` green).
- [ ] Relocated SDK E2E proof: Relocated `atlantis_project test --project <RuinsPrototype copy> --replay <m2a_exit_gate.atlantis-replay.jsonl> --timing-json <timing.json> --json` exits `0` with `"ok":true` and Vulkan Validation Layers clean.
- [ ] Performance gate: Check `atlantis_runtime --gate --applies` (expected `applies: false`; run clean Release `--gate --json` if matched).

## Rollback Plan

Revert the implementation PR commit; `Atlantis.Engine.Generators` and `examples/csharp/RuinsPrototype/` are purely additive, `Atlantis.Sdk.props` uses `Condition="Exists(...)"`, and zero native C++ runtime/renderer/tool files are touched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas; all listed checks must pass before opening the implementation PR.
