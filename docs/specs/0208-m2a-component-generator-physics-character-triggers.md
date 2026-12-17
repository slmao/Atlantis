# Spec 0208: Pure-Value `[AtlantisComponent]` Source Generator, Deterministic Collision & Character Controller, Trigger Volumes, and M2A Broken-Bridge Prototype (M2A-2)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-18
- **Related Plan(s):** [Plan 0208](../plans/0208-m2a-component-generator-physics-character-triggers.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) (Accepted), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md) (Accepted), [ADR 0248](../adr/0248-batched-capi-replay-contract-and-dotnet11-mobile-amendment.md) (Accepted), [ADR 0249](../adr/0249-component-source-generator-and-deterministic-physics-boundary.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Complete Milestone **M2A (Playable Prototype)** on top of merged [Spec 0207](0207-m2a-batched-capi-input-actions-and-replay.md) (M2A-1) by delivering: (1) a zero-NuGet Roslyn incremental Source Generator (`Atlantis.Engine.Generators`) enforcing pure-value C11-blittable `[AtlantisComponent]` structs with compile-time diagnostics (`ATL001`–`ATL004`), runtime CLR-vs-C11 layout verification, dense unmanaged `ComponentStore`, and static `atlantis.gameplay_schema/1` JSON export; (2) a deterministic, pure-managed `PhysicsWorld`, kinematic capsule `CharacterController`, and `TriggerVolume` (`Enter`/`Stay`/`Exit`) layer in `Atlantis.Engine` with zero native/third-party physics dependencies; and (3) a runnable standalone M2A exit-gate prototype (`examples/csharp/RuinsPrototype/`) demonstrating jumping across a broken bridge, collecting a crystal at most once, retrying from a checkpoint after falling, and bit-identical reproduction from a committed `atlantis.input_replay/1` file in both zero-GPU headless and live Vulkan runs.

## Motivation / Problem Statement

1. **No Compile-Time Value-Component Contract or Static Gameplay Schema:** Gameplay modules (`GameLogic`) currently store ad hoc private fields with no compile-time guard preventing managed references (`string`, classes, arrays) or ambiguous `bool` widths from leaking into data-oriented gameplay components, and no build-time static schema (`atlantis.gameplay_schema/1`) that M2B's Editor Inspector can read without loading untrusted user DLLs.
2. **No Deterministic Collision, Character Controller, or Triggers:** `Atlantis.Engine` currently exposes raw entity transforms and input actions, leaving gameplay with no collision queries, ground/ledge/jump locomotion, or pickup/hazard/checkpoint trigger events needed to meet M2A's exit gate (*"jump across a broken bridge, collect a crystal once, retry after falling, and reproduce the run from a recorded input file"*).
3. **Strict Zero-NuGet & Deferred Third-Party Physics Discipline:** Per [ADR-0113](../adr/0113-dotnet-toolchain-and-build-integration.md) and [docs/project-blueprint.md](../project-blueprint.md) §7, `NuGet.config` clears all package sources and third-party physics SDK selection (e.g., Jolt Physics) remains deferred to a dedicated future spec/ADR. M2A needs a deterministic simulation layer and Source Generator that build 100% offline with zero NuGet packages and zero native/C++ engine churn.

## Goals

- Add pure-value `[AtlantisComponent]` metadata, C11 layout calculation + runtime CLR layout verification (`ComponentLayout`), dense unmanaged `ComponentStore` (exposed via `IGameContext.Components`), and deterministic `atlantis.gameplay_schema/1` JSON export to `Atlantis.Engine`.
- Add `Atlantis.Engine.Generators` — a zero-NuGet Roslyn `IIncrementalGenerator` referencing only the installed `.NET 10` SDK's bundled Roslyn assemblies — enforcing `ATL001`–`ATL004` compile-time diagnostics, generating reflection-free layout descriptors and assembly-level schema exporters, and staged automatically in the Windows SDK (`Atlantis.Sdk.props`).
- Add pure-managed, deterministic `PhysicsWorld` (static AABB colliders, `Raycast`, `OverlapBox`, `TriggerVolume` with `Enter`/`Stay`/`Exit` events) and kinematic capsule `CharacterController` (gravity, ground/slope detection, coyote time, jump buffer, step-up, wall sliding, checkpoint `Teleport`) inside `Atlantis.Engine`, running identically in headless `ReplayRunner` and live Vulkan `GameHost.Run`.
- Deliver `examples/csharp/RuinsPrototype/` as a runnable standalone Atlantis project + committed `replays/m2a_exit_gate.atlantis-replay.jsonl` verifying the full M2A exit gate in headless tests, live Vulkan tests, and relocated `atlantis_project test --replay --json`.

## Non-Goals

- Does **not** introduce third-party rigid-body physics libraries (Jolt, PhysX, Bullet), dynamic rigid-body stacking, ragdolls, or triangle-mesh BVH cooking (deferred to a dedicated physics spec/ADR).
- Does **not** modify any C++ runtime, rendering, or tool modules (`Atlantis::RuntimeHost`, `atlantis_runtime.exe`, `atlantis_runtime_capi`, `RHI`, `VulkanBackend`, `Renderer`, `RenderGraph`, `World`, `Connection`, `Remote`, `Cli`, `Authoring`, `Atlantis.Gameplay`, `Atlantis.Editor`, `Atlantis::ProjectModel`, or `Atlantis::ProjectCli`).
- Does **not** add skeletal skinning, audio, HUD/menus, runtime save/load, or Editor Inspector UI ingestion of `atlantis.gameplay_schema/1` (M2B / M3 scope).
- Does **not** add any NuGet dependency (`PackageReference` stays forbidden everywhere).

## Requirements

### Functional

- **R1 — Pure-Value `[AtlantisComponent]`, Layout Verification, `ComponentStore`, and Gameplay Schema (`Atlantis.Engine`):**
  - Define `[AtlantisComponent]` (`AttributeTargets.Struct`, `AllowMultiple = false`), `ComponentFieldKind`, `ComponentFieldDescriptor`, `ComponentLayoutDescriptor`, and `ComponentLayout`:
    - `ComponentLayout.ComputeC11Layout(...)` computes exact C11/C++ natural alignment, per-field byte offsets, and tail-padded `SizeBytes`.
    - `ComponentLayout.VerifyLayout<T>(ComponentLayoutDescriptor expected)` (`where T : unmanaged`) verifies `Unsafe.SizeOf<T>()` and every field's `Marshal.OffsetOf<T>(name)` match `expected` byte-for-byte without using `unsafe` code, throwing `InvalidOperationException` on mismatch.
    - `ComponentLayout.ExportGameplaySchemaJson(IReadOnlyList<ComponentLayoutDescriptor>)` emits deterministic `atlantis.gameplay_schema/1` JSON (`schema`, `components[]` with `typeId`, `name`, `sizeBytes`, `alignmentBytes`, `fields[]`).
  - Define dense unmanaged `ComponentStore` keyed by `EntityGuid` (`Set<T>`, `TryGet<T>`, `Has<T>`, `Remove<T>`, `RemoveAll`, `Count<T>`, `ForEach<T>`, `Clear`, constrained to `where T : unmanaged`, zero boxing, zero reflection, deterministic iteration order).
  - Expose `ComponentStore Components { get; }` on `IGameContext` (owned per session by both `GameHost.Run` and `ReplayRunner.RunHeadless`).
- **R2 — Zero-NuGet Roslyn Source Generator (`src/csharp/Atlantis.Engine.Generators/`, SDK Staging):**
  - Build `Atlantis.Engine.Generators.dll` (`net10.0`) referencing only `$(MSBuildToolsPath)\Roslyn\bincore\Microsoft.CodeAnalysis.dll` and `Microsoft.CodeAnalysis.CSharp.dll` (`Private="false"`), with zero `PackageReference` and zero `unsafe`/P/Invoke.
  - Enforce compile-time diagnostics on every `[AtlantisComponent]` declaration:
    - `ATL001` (Error): Must be a `partial struct` (rejects classes, records, non-`partial` structs).
    - `ATL002` (Error): Field type must be an allowed blittable/unmanaged value type (`sbyte`, `byte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong`, `float`, `double`, `Vector2`, `Vector3`, `Vector4`, `Quaternion`, `EntityGuid`, `AssetGuid`, integer-backed `enum`, or nested `[AtlantisComponent]` struct); explicitly rejects managed references (`string`, `object`, classes, arrays), pointers, `nint`/`nuint`, `char`, and non-blittable `bool`.
    - `ATL003` (Error): Generic structs and empty structs (zero instance fields) are forbidden.
    - `ATL004` (Error): Explicit `[StructLayout(LayoutKind.Auto)]` is forbidden.
  - Emit `<TypeName>.AtlantisComponent.g.cs` (`[StructLayout(LayoutKind.Sequential)]` if absent, `AtlantisLayout`, `VerifyAtlantisLayout()`) and `AtlantisGeneratedComponents.g.cs` (`All`, `VerifyAllLayouts()`, `ExportSchemaJson()`).
  - Stage `Atlantis.Engine.Generators.dll` into `<sdk>/sdk/dotnet/` in `cmake/AtlantisDistribution.cmake` + `cmake/stage_windows_sdk.cmake` and auto-attach it via `<Analyzer Include="$(MSBuildThisFileDirectory)Atlantis.Engine.Generators.dll" Condition="Exists(...)" />` in `cmake/templates/Atlantis.Sdk.props.in`.
- **R3 — Deterministic `PhysicsWorld` & `TriggerVolume` (`Atlantis.Engine`):**
  - Provide `PhysicsLayers`, `Aabb`, `StaticCollider`, `TriggerVolume`, `TriggerEventKind` (`Enter`, `Stay`, `Exit`), `TriggerEvent`, and `RaycastHit`.
  - Provide deterministic `PhysicsWorld`:
    - Static box colliders (`AddStaticBox`, `UpdateStaticBox`, `SetStaticColliderEnabled`, `RemoveStaticCollider`) filtered by `uint layerMask`.
    - Queries: `Raycast(origin, direction, maxDistance, layerMask, out RaycastHit)` (nearest slab intersection with exact unit face normal) and `OverlapBox(bounds, layerMask, List<EntityGuid>)`.
    - Trigger volumes (`AddTriggerBox`, `SetTriggerEnabled`, `RemoveTrigger`) and `EvaluateTriggers(actorEntity, actorBounds, actorLayerMask, List<TriggerEvent>)` emitting exact `Enter`, `Stay`, and `Exit` events in deterministic registration order (including `Exit` when an overlapped trigger is disabled or removed), allocating **0 bytes** in steady state when reusing `List<TriggerEvent>`.
- **R4 — Deterministic Kinematic Capsule `CharacterController` (`Atlantis.Engine`):**
  - Provide `CharacterControllerConfig` (`Radius`, `Height`, `Gravity`, `MoveSpeed`, `AirControl`, `JumpSpeed`, `StepHeight`, `MaxSlopeDegrees`, `CoyoteTime`, `JumpBufferTime`) and `CharacterMoveResult` (`Position`, `Velocity`, `IsGrounded`, `GroundNormal`, `HitWall`, `HitCeiling`, `SteppedUp`).
  - `CharacterController.Step(PhysicsWorld, Vector2 moveInput, bool jumpPressed, bool jumpHeld, float fixedDeltaTime, uint collisionMask)` executes deterministic fixed-step movement: horizontal acceleration/air control, gravity, coyote time + jump buffering, axis-separated collision resolution with ledge step-up (`StepHeight`), wall/ceiling clamping, and `Teleport(Vector3)` (clearing velocity/timers cleanly for checkpoint respawn), allocating **0 bytes** per tick.
- **R5 — M2A Exit-Gate Standalone Prototype (`examples/csharp/RuinsPrototype/`):**
  - Add standalone project `examples/csharp/RuinsPrototype/` (`atlantis.project.json`, `assets/asset_catalog.txt`, `assets/meshes/block.mesh.txt`, `assets/scenes/broken_bridge.scene.txt`, `src/GameLogic/`, `src/Launcher/`, `replays/m2a_exit_gate.atlantis-replay.jsonl`).
  - `RuinsPrototype.GameLogic` defines pure-value `[AtlantisComponent]` structs (`PlayerProgress`, `CrystalPickup`, `CheckpointMarker`), verifies `AtlantisGeneratedComponents.VerifyAllLayouts()` on startup, runs `PhysicsWorld` + `CharacterController` + `TriggerVolume` (`Checkpoint`, `Hazard`, `Crystal`), binds `InputActionMap` (`Move`, `Jump`, `Exit`), and syncs moving/pickup entity transforms via batched `IWorldView.SetTransforms`.
  - Committed `replays/m2a_exit_gate.atlantis-replay.jsonl` executes the complete M2A exit-gate sequence deterministically: fall into broken-bridge gap -> hazard trigger respawns at checkpoint (`RetryCount == 1`) -> run and jump across broken bridge -> land on far platform -> collect crystal (`CrystalsCollected == 1`) -> re-enter crystal trigger without double-counting (`CrystalsCollected` remains `1`).

### Non-functional

- **Zero steady-state allocation in `CharacterController.Step`, `PhysicsWorld.EvaluateTriggers`, and `ComponentStore` lookups:** Verified by managed allocation tests asserting `0` allocated bytes after warmup.
- **Exact C11 <-> C# ABI layout parity:** Verified mechanically by compiling a matching C11 test struct (`_Static_assert` on `sizeof`/`offsetof`) and asserting C# `AtlantisLayout` + `ComponentLayout.VerifyLayout<T>` match byte-for-byte.
- **Zero NuGet & preserved interop quarantine:** `ctest -R "csharp: rules"` and `RuinsPrototype.GameLogic` IL zero-P/Invoke metadata audit pass 100%.
- **Zero native C++ runtime/renderer changes:** `src/runtime/`, `src/renderer/`, `src/render_graph/`, `src/rhi/`, `src/vulkan_backend/`, `src/world/`, `src/connection/`, `src/remote/`, `src/cli/`, `src/authoring/`, and `src/tools/` remain completely unmodified.

## Proposed Design

```mermaid
flowchart TD
    SG["Atlantis.Engine.Generators (Zero-NuGet Roslyn IIncrementalGenerator)"] -->|"ATL001-ATL004 + Layout & Schema .g.cs"| GL["GameLogic (RuinsPrototype / User Project)"]
    GL --> CS["ComponentStore (Dense Unmanaged Sparse Set)"]
    GL --> PW["PhysicsWorld (Static AABB + Raycast + TriggerVolume Enter/Stay/Exit)"]
    GL --> CC["CharacterController (Deterministic Capsule Move/Jump/StepUp/Teleport)"]
    GL -->|"Batched SetTransforms + InputActionMap"| GH["GameHost (Live Vulkan) / ReplayRunner (Zero-GPU Headless)"]
    SG -->|"atlantis.gameplay_schema/1"| M2B["Future M2B Editor Inspector (Static Schema)"]
```

## Architectural Impact

**Yes — introduces a zero-NuGet Roslyn Source Generator assembly, the `[AtlantisComponent]` / `atlantis.gameplay_schema/1` contract, and a pure-managed deterministic collision/character/trigger simulation boundary.** Recorded in [ADR 0249](../adr/0249-component-source-generator-and-deterministic-physics-boundary.md):
- Zero-NuGet Roslyn incremental generator referencing SDK-bundled Roslyn assemblies (`ATL001`–`ATL004`, C11 layout parity, `atlantis.gameplay_schema/1`).
- Pure-managed deterministic `PhysicsWorld` / `CharacterController` / `TriggerVolume` layer inside `Atlantis.Engine` (deferring third-party rigid-body physics engines per Blueprint §7).
- Standalone `examples/csharp/RuinsPrototype/` as the canonical M2A exit-gate project.

## Alternatives Considered

- **Embed Jolt Physics in C++ immediately for M2A:** Rejected per [docs/project-blueprint.md](../project-blueprint.md) §7; pulling in a third-party C++ physics SDK, CMake FetchContent/vendoring, and C ABI physics bindings before M2A's platformer prototype even needs rigid-body dynamics adds heavy dependency/maintenance cost and breaks zero-native headless parity.
- **Use runtime `System.Reflection` to inspect `[AtlantisComponent]` fields instead of a Roslyn Source Generator:** Rejected because reflection fails to catch illegal managed/non-blittable fields at compile time, is fragile under Native AOT / IL trimming, and cannot statically guarantee layout validity at build time.
- **Reference `Microsoft.CodeAnalysis.CSharp` from NuGet:** Rejected per [ADR-0113](../adr/0113-dotnet-toolchain-and-build-integration.md) (`NuGet.config` clears all package sources); referencing `$(MSBuildToolsPath)\Roslyn\bincore\Microsoft.CodeAnalysis*.dll` from the pinned `.NET 10` SDK works 100% offline with zero NuGet packages.

## Testing & Verification Plan

1. **C11 Layout Parity Test (`tests/csharp/component_layout_c11_test.c`):** Pure-C11 compilation verifying exact `sizeof` and `offsetof` values for a mixed-alignment reference struct matching C#'s generated `AtlantisLayout`.
2. **Source Generator Compile Probes (`tests/csharp/component_probes/`):** Real `dotnet build` probes against staged `Atlantis.Engine.Generators.dll` asserting exact compile failures for `ATL001` (non-partial/class), `ATL002` (`string` / `bool` fields), `ATL003` (empty/generic struct), and `ATL004` (`LayoutKind.Auto`), plus passing compiling twin calling `VerifyAllLayouts()` and emitting `atlantis.gameplay_schema/1`.
3. **Managed `Atlantis.Engine.Tests` (`ctest -L csharp`):**
   - `components-physics`: `ComponentStore` CRUD/deterministic iteration, `ComponentLayout.VerifyLayout<T>` matching C11 offsets, `ExportGameplaySchemaJson`, `PhysicsWorld` static collisions + `Raycast` + `OverlapBox`, `TriggerVolume` `Enter`/`Stay`/`Exit` (+ disable/remove `Exit` + 0-byte steady-state allocation), and `CharacterController` jump/coyote/step-up/wall-slide/teleport (+ 0-byte steady-state allocation).
   - `m2a-prototype-headless`: Zero-GPU `ReplayRunner.RunHeadless` executing `examples/csharp/RuinsPrototype/replays/m2a_exit_gate.atlantis-replay.jsonl` twice, asserting `RetryCount == 1`, `CrystalsCollected == 1` (at most once on re-entry), `VerifyAllLayouts()`, `RuinsPrototype.GameLogic` zero-P/Invoke IL metadata audit, and bit-identical final transforms.
   - `m2a-prototype-live`: Live Vulkan `GameHost.Run` executing the identical `RuinsPrototype` + `m2a_exit_gate.atlantis-replay.jsonl` against cooked `broken_bridge.scene.txt`, asserting bit-identical final player transform vs headless `ReplayRunner`, `RetryCount == 1`, `CrystalsCollected == 1`, and **Vulkan Validation Layers clean**.
   - `csharp: rules`: Confirms zero NuGet and zero interop leak across all projects including `Atlantis.Engine.Generators` and `examples/csharp/RuinsPrototype/`.
4. **Relocated SDK E2E Proof:** Copy staged `atlantis-sdk-win-x64` to a temp directory, copy `examples/csharp/RuinsPrototype/` to a temp project directory, run `atlantis_project test --project <tmp> --replay <tmp>/replays/m2a_exit_gate.atlantis-replay.jsonl --timing-json <tmp>/timing.json --json` -> exit `0`, `"ok":true`, valid timing JSON, **Vulkan Validation Layers clean**.
5. **Performance Gate:** Run `git diff --name-only origin/main...HEAD | atlantis_runtime --gate --applies` (expected `applies: false` because zero native engine/runtime source files change; if `applies: true`, execute clean Release `--gate --json`).

## Risks & Open Questions

- **MSBuild Roslyn Assembly Path Across `.NET 10` Patch Versions:** `$(MSBuildToolsPath)\Roslyn\bincore\Microsoft.CodeAnalysis*.dll` is a standard `.NET SDK` layout invariant across all `10.0.1xx` patch bands (pinned by `global.json`); verified offline on `.NET 10.0.113` for both `ProjectReference` and prebuilt `<Analyzer Include="..." />`.
- **Slope Support in Kinematic `CharacterController`:** M2A's broken-bridge geometry uses axis-aligned platforms and ledges (`StepHeight` handles stairs/curbs cleanly); arbitrary rotated/ramped mesh colliders are explicitly deferred to a future physics spec if M3 requires sloped ramps.

## Out of Scope / Future Work

- **M2B (Project Content Tools):** Editor project-manifest workflow, static `atlantis.gameplay_schema/1` rendering in Editor Inspector, glTF/Prefab asset swaps, and broken-reference diagnostics.
- **M3 (`Ruins Adventure` Full Vertical Slice):** glTF skeletal skinning animations, audio, HUD/menus, save/load, and level switching.
- **Future Rigid-Body Physics Spec (Data-Gated):** Native rigid-body dynamics / third-party physics SDK (e.g., Jolt) behind `atlantis_runtime_capi` if future games require full rigid-body simulation.
