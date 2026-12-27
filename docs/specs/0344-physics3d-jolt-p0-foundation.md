# Spec 0344: 3D Physics Foundation (P0 — Jolt Physics Core, C ABI v1.33 & Deterministic Replay)

- **Status:** Approved
- **Author:** AI Agent
- **Created:** 2026-12-28
- **Related Plan(s):** [Plan 0344](../plans/0344-physics3d-jolt-p0-foundation.md)
- **Approval:** Approved by human reviewer (slmao, 2026-12-28, merged [PR #771](https://github.com/slmao/Atlantis/pull/771))
- **Related ADR(s):** [ADR 0378](../adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Numbering note: reserves `0342` / `0376` (merged on `origin/main`) and `0343` / `0377` (in-flight `spec/0343-android-lightweight-probe-world-gi`).

## Summary

Integrates [Jolt Physics](https://github.com/jrouwe/JoltPhysics) (`v5.7.0`, MIT) behind a new Core-only native module `src/physics/` (`Atlantis::Physics`), exposes an independent opaque `AtlantisPhysicsWorld*` handle over additive **C ABI `v1.33`** in `atlantis_runtime_capi` (requiring no `AtlantisRuntime*` or Vulkan device), wires opt-in fixed-step 3D physics (`IPhysics3DModule` / `IGameContext.Physics3D`) into `Atlantis.Engine` alongside untouched legacy `PhysicsWorld`, and delivers an end-to-end C# sample (`examples/csharp/PhysicsPlayground/`) verified across Live Vulkan and zero-GPU `ReplayRunner` plus a 1,000-box stress benchmark.

## Motivation / Problem Statement

Today Atlantis has no native 3D rigid-body physics engine: [PhysicsWorld.cs](../../src/csharp/Atlantis.Engine/PhysicsWorld.cs) provides a pure-managed static AABB, raycast, trigger, and kinematic capsule layer ([ADR 0249](../adr/0249-component-source-generator-and-deterministic-physics-boundary.md), [ADR 0262](../adr/0262-builtin-scene-physics-components-and-transform-sync.md)). That suffices for static platformers (`RuinsAdventure`, `TimedRacing`), but cannot simulate dynamic rigid bodies, stacking, impulses, rotational dynamics, or general 3D physical interaction.

Per [project-blueprint.md](../project-blueprint.md) §7, third-party physics integration requires a dedicated Spec, Plan, and ADR. P0 establishes the complete vertical slice (build -> native module -> C ABI -> C# fixed-step -> Live/zero-GPU replay parity) before layering general shapes/queries/events (P1), Editor/scene assets (P2), `CharacterVirtual` (P3), and joints (P4) in follow-up Specs.

### Phased 3D Physics Roadmap (Context Only — Only P0 Is Authorized Here)

| Phase | Scope | Exit Gate |
| --- | --- | --- |
| **P0 (This Spec)** | Jolt `v5.7.0` `FetchContent`, `Atlantis::Physics`, C ABI `v1.33`, fixed-step driver, Static/Dynamic Box bodies, impulses, batched pose sync, `PhysicsPlayground` | Live + zero-GPU `ReplayRunner` match over 600 ticks; 1,000-box stress passes; legacy suites untouched |
| **P1 (Future Spec)** | Kinematic bodies, Sphere/Capsule, materials, layer/mask filtering, Raycast/Overlap/ShapeCast, CCD, Contact & Trigger `IEventBus` events | Box pushing, moving platforms, thin-wall CCD, deterministic event ordering |
| **P2 (Future Spec)** | `atlantis.scene_components/1` 3D components, Inspector authoring, debug wireframes, ConvexHull / Static TriangleMesh / HeightField + offline cache | Editor-built collision levels match across save/reload, publish, and headless |
| **P3 (Future Spec)** | `CharacterVirtual` (slopes, stairs, moving platforms, pushing, root motion) + opt-in `RuinsAdventure` migration sample | Independent migration sample clears level while legacy replay remains green |
| **P4 (Future Spec)** | Constraints/joints (`Fixed`, `Hinge`, `Slider`, `Distance/Spring`, `6DOF`), ragdoll, vehicle trials | Hinged door, ragdoll, and vehicle verification samples |
| **P5 (Future Spec)** | Multithreaded `JobSystemThreadPool` scaling, cross-platform bit-exact lockstep, state snapshots, batch AI worlds | Scoped individually against measured workloads |

## Goals

- Pin Jolt Physics `v5.7.0` (MIT) via `cmake/AtlantisJolt.cmake` (`FetchContent` + SHA-256) with deterministic CPU-only configuration across Windows (`win-x64`), Linux headless CI (`linux-x64`), and Android (`arm64-v8a`).
- Isolate Jolt strictly inside `src/physics/` (`Atlantis::Physics`), depending only on `Atlantis::Core`, with zero Jolt or graphics/windowing headers exposed publicly.
- Export standalone `AtlantisPhysicsWorld*` in `atlantis_runtime_capi` `v1.33` so zero-GPU `ReplayRunner` executes identical native Jolt physics without initializing Vulkan.
- Unify fixed-step execution across `GameHost` (Live & offscreen `--headless`) and `ReplayRunner` (zero-GPU), stepping physics once per fixed tick between `FixedSimulation` and `FixedPostPhysics`.
- Keep existing managed `PhysicsWorld`, `CharacterController`, `BoxCollider`, `TriggerBox`, and all legacy samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing`, `Tidefront`) 100% intact and zero-native-dependency.
- Ship `examples/csharp/PhysicsPlayground/` (ground + box stack + impulse box) with committed `atlantis.input_replay/1` verified across Live Vulkan and zero-GPU `ReplayRunner`, plus a 1,000-box stress benchmark.

## Non-Goals

- Replacing or altering existing managed `PhysicsWorld`/`CharacterController` behavior or legacy replay baselines.
- 2D physics, custom solvers, multi-backend physics abstraction layers, or GPU compute physics (`JPH_USE_VK/DX12/MTL/CPU_COMPUTE` disabled).
- P1–P5 capabilities (Kinematic bodies, Sphere/Capsule, queries, CCD, Contact/Trigger events, Editor Inspector/wireframes, ConvexHull/TriangleMesh/HeightField, `CharacterVirtual`, joints, multithreaded job pools, cross-platform bit-exact lockstep).

## Requirements

### Functional

- **R1 — Pinned Jolt Dependency & Build Isolation (`cmake/AtlantisJolt.cmake`):**
  - Declare `JoltPhysics` via `FetchContent_Declare` pinned to `v5.7.0` commit archive (`cf16769bb0ede9c45d57d06068ff0689e9702f5c`, SHA-256 verified against the downloaded archive, `DOWNLOAD_EXTRACT_TIMESTAMP TRUE`, `SOURCE_SUBDIR Build`), automatically cached by Linux CI's `FETCHCONTENT_BASE_DIR` key ([ADR 0367](../adr/0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md) D2).
  - Scope Jolt CMake options before `FetchContent_MakeAvailable`: `BUILD_SHARED_LIBS=OFF`, `JPH_BUILD_SHARED_LIBS=OFF`, `TARGET_UNIT_TESTS=OFF`, `TARGET_HELLO_WORLD=OFF`, `TARGET_PERFORMANCE_TEST=OFF`, `TARGET_SAMPLES=OFF`, `TARGET_VIEWER=OFF`, `OVERRIDE_CXX_FLAGS=OFF`, `INTERPROCEDURAL_OPTIMIZATION=OFF`, `ENABLE_INSTALL=OFF`, `USE_STATIC_MSVC_RUNTIME_LIBRARY=OFF` (matches Atlantis dynamic MSVC CRT `/MD`/`/MDd`), `CROSS_PLATFORM_DETERMINISTIC=ON`, `DOUBLE_PRECISION=OFF`, `JPH_USE_DX12=OFF`, `JPH_USE_VK=OFF`, `JPH_USE_MTL=OFF`, `JPH_USE_CPU_COMPUTE=OFF`, `JPH_DEBUG_RENDERER=OFF`, `JPH_PROFILE_ENABLED=OFF`, `JPH_OBJECT_STREAM=OFF`.
  - Lock portable x86_64 SIMD baseline (`USE_SSE4_1=ON`, `USE_SSE4_2=ON`, `USE_AVX=OFF`, `USE_AVX2=OFF`, `USE_AVX512=OFF`, `USE_F16C=OFF`, `USE_FMADD=OFF`, `USE_LZCNT=OFF`, `USE_TZCNT=OFF`) consistent with [AtlantisTextureCodecs.cmake](../../cmake/AtlantisTextureCodecs.cmake); ARM64 Android uses standard NEON; static archives build with `-fPIC` on Linux/Android.
  - Add top-level option `ATLANTIS_ENABLE_PHYSICS_JOLT` (default `ON` on Windows, Linux `x64` per [ADR 0378](../adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md) D5, and Android `arm64-v8a`). When `OFF`, C ABI builds cleanly and physics world creation returns `ATLANTIS_RESULT_REFUSED` with a diagnostic message.
  - Stage Jolt's MIT `LICENSE` to `third_party/JoltPhysics/LICENSE` in `atlantis_windows_sdk_dist` and `atlantis_linux_sdk_dist`.

- **R2 — Independent Native `Atlantis::Physics` Module (`src/physics/`):**
  - Target `Atlantis::Physics` depends publicly on `Atlantis::Core` only and privately links `Jolt::Jolt`. Public headers under `src/physics/include/atlantis/physics/` must contain zero `<Jolt/...>`, Vulkan, RHI, Renderer, RenderGraph, Platform, World, Editor, or OS headers (enforced by include-scanning test `tests/physics/module_boundary_tests.cpp`).
  - Manage process-global Jolt initialization (`RegisterDefaultAllocator`, `Factory::sInstance`, `RegisterTypes`) via a thread-safe reference counter; unregister and delete `Factory::sInstance` only after the last world and all its shapes are destroyed, supporting repeated create/destroy lifecycles cleanly.
  - Each `PhysicsWorld` independently owns its `JPH::PhysicsSystem`, `TempAllocatorImpl`, `JobSystemSingleThreaded` (P0 single-threaded stepping; external calls confined to owner thread), broadphase/object layer filters (`NonMoving` vs `Moving`), generation-validated slot table (`WorldId` + `Slot` + `Generation`), `EntityRef` (`EntityGuid` + `uint64_t entityGeneration`) mapping (never truncating GUID into `BodyID`), and reusable output buffers.
  - Units & coordinates: SI (meters, kilograms, seconds), right-handed Y-up, default gravity `(0, -9.81, 0)`. Native poses are world position + unit quaternion `(x, y, z, w)`. P0 validates root-level, unit-scale, center-aligned boxes and rejects non-finite values, non-positive extents/mass, or invalid scale with explicit diagnostics.
  - Operations:
    - `create(config)` / `destroy()` with explicit capacity limits (`maxBodies`, `maxBodyPairs`, `maxContactConstraints`, `tempAllocatorBytes`); fail cleanly on invalid config or allocation failure with zero leaked state.
    - `applyCommands(commands, outFailedIndex)`: supports `CreateBoxBody` (`Static` / `Dynamic`, half-extents, mass, friction, restitution, linear/angular damping, allowSleep, initial position/rotation/velocity, `EntityRef`), `DestroyBody` (remove then destroy), `SetBodyEnabled`, `AddImpulse` (wakes dynamic body), `Teleport` (position, rotation, explicit `clearVelocity` flag). Pre-validates the entire batch before mutating Jolt state; on failure returns error + `outFailedIndex` without partial mutation.
    - `step(fixedDt, tickIndex)`: validates finite `fixedDt > 0`, rejects duplicate/out-of-order re-entry for the same tick, invokes `PhysicsSystem::Update(fixedDt, 1, tempAllocator, jobSystem)`, and checks Jolt `EPhysicsUpdateError` flags (no silent capacity exhaustion).
    - `readChanges(outStates, capacity, outCount, outRequired)`: returns changed/active dynamic body states in deterministic handle order (`BodyHandle`, `EntityGuid`, `EntityGeneration`, `Position`, `RotationQuat`, `LinearVelocity`, `AngularVelocity`, flags `IsSleeping | JustSlept | Teleported`). Explicitly tracks previously active bodies so a body's **final pose on the tick it enters sleep** is always reported.

- **R3 — Additive C ABI `v1.33` (`src/runtime/capi/`):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` `32u -> 33u` (`1.33.0`). Keep legacy `NativeMethods.ExpectedAbiMinor = 11u` unchanged so non-physics callers retain backward compatibility.
  - Add opaque `typedef struct AtlantisPhysicsWorld AtlantisPhysicsWorld;` and pure-C11 structs (`struct_size`, fixed-width integers, explicit padding) & exports requiring **no** `AtlantisRuntime*`:
    - `atlantis_physics_is_available()`
    - `atlantis_physics_world_create(const AtlantisPhysicsWorldConfigV1*, AtlantisPhysicsWorld**)`
    - `atlantis_physics_world_destroy(AtlantisPhysicsWorld*)`
    - `atlantis_physics_apply_commands(AtlantisPhysicsWorld*, const AtlantisPhysicsCommandV1*, uint32_t count, uint32_t* out_failed_index)`
    - `atlantis_physics_step(AtlantisPhysicsWorld*, float fixed_dt, uint64_t tick_index)`
    - `atlantis_physics_read_changes(AtlantisPhysicsWorld*, AtlantisPhysicsBodyStateV1* out_states, uint32_t capacity, uint32_t* out_count, uint32_t* out_required)`
  - When `capacity < required`, `atlantis_physics_read_changes` writes `*out_required` and returns `ATLANTIS_RESULT_REFUSED` without re-simulating; caller resizes and re-reads the exact tick snapshot.
  - Diagnostics flow through existing thread-local `atlantis_rt_last_error()` and `AtlantisResult`.

- **R4 — Managed `Atlantis.Engine` Coexistence, Unified Fixed-Step & Pose Sync:**
  - Add opt-in `IPhysics3DModule` (`Physics3DWorldConfig GetPhysics3DConfig()`) and optional `IPhysics3DPostStep` (`void OnPostPhysics(IGameContext context, float fixedDeltaTime)`). Expose `IPhysics3DView Physics3D` on `IGameContext` (default `DisabledPhysics3DView.Instance`).
  - Modules **not** implementing `IPhysics3DModule` never load or create a Jolt world; existing zero-native tests remain green. Modules implementing `IPhysics3DModule` fail fast before `OnStart` with a clear diagnostic if `atlantis_runtime_capi` is missing, ABI `< 1.33`, or built with `ATLANTIS_ENABLE_PHYSICS_JOLT=OFF`.
  - Extract a single internal fixed-step driver shared by `GameHost.RunLiveFixedTickPhase`, `GameHost.RunFixedTickPhase`, and `ReplayRunner.RunHeadlessCore`:
    1. Tick start: `Events.AdvanceTick()` once per tick; synchronize previously committed entity lifecycle changes.
    2. Gameplay intent: `SystemScheduler.RunFixedTick` executes `FixedPrePhysics` + `FixedSimulation` (both normal and Profiler paths); plain `IGameModule` executes `OnFixedTick`. Commands (`CreateBox`, `Destroy`, `SetEnabled`, `AddImpulse`, `Teleport`) enqueue into reusable managed buffers (`0 B/tick` steady state).
    3. Physics step: flush queued commands in stable order (`atlantis_physics_apply_commands`), execute one `atlantis_physics_step(fixedDt, tickIndex)` (guarded by scene generation + tick), read changed poses (`atlantis_physics_read_changes`), and batch-write Dynamic transforms via `IWorldView.SetTransforms` (converting quaternion to ADR-0050 `Ry * Rx * Rz` Euler solely on the render-world writeback edge; never feeding Euler round-trips back into Jolt).
    4. Post-physics: `SystemScheduler.RunFixedTick` executes `FixedPostPhysics` (normal & Profiler paths); plain `IGameModule` implementing `IPhysics3DPostStep` executes `OnPostPhysics`. Post-step commands queue for the next tick.
    5. Tick end: existing `ApplyWorldCommands`, `commands.Flush`, scene-transition swap/teardown, and exit rules. `OnUpdate` never advances physics; pause/exception/quit/discarded scenes never spuriously step physics.
  - Scene switch / restart / error teardown cleanly destroys the previous `AtlantisPhysicsWorld*` (prepare-then-commit on scene switch preserves old state on validation failure).
  - Quarantine all P/Invoke declarations and unsafe/fixed buffers under `src/csharp/Atlantis.Engine/Native/` (`csharp: rules` green, zero NuGet).

- **R5 — End-to-End Sample (`examples/csharp/PhysicsPlayground/`) & 1,000-Box Stress:**
  - Deliver standalone C# sample `examples/csharp/PhysicsPlayground/` (`atlantis.project.json`, static ground + stacked dynamic boxes + impulse-driven box) with committed 600-tick (`60 Hz`) input replay (`replays/stack_impulse.atlantis-replay.jsonl`).
  - Verify exact state match (positions, rotations, velocities, sleep flags in canonical key order — never raw padded struct `memcmp`) across 3 zero-GPU `ReplayRunner` runs and Live Vulkan `GameHost.Run` (`VVL = 0`).
  - Add 1,000-box stress test (`10 x 10` columns x `10` boxes high) reporting warmup, active-fall, and sleep-phase `p50/p95/p99` step & sync times, active counts, native memory, boundary crossings, and managed allocations (`0 B/tick` steady-state target after warmup), with zero non-finite values, missing bodies, or capacity errors.

- **R6 — Legacy Preservation & Multi-Platform Delivery:**
  - Keep existing `PhysicsWorld`, `CharacterController`, `BoxCollider`, `TriggerBox`, `RuinsPrototype`, `RuinsAdventure`, `TimedRacing`, and `Tidefront` behavior and replay baselines unchanged.
  - Validate on Windows x64 (Debug + Release, zero-GPU + Live Fatal-VVL + relocated SDK + zero-SDK publish + performance gate applicability check), Linux x64 headless CI (`run_tier1.sh` / `run_tier3.sh` + `FETCHCONTENT_BASE_DIR` caching), and Android `arm64-v8a` (NDK compile/link of `libatlantis_runtime_capi.so`; on-device step if hardware is attached, otherwise explicitly documented as cross-compile verified).

### Non-functional

- **Performance:** O(1) P/Invoke crossings per fixed tick (batched `apply_commands`, `step`, `read_changes`, `SetTransforms`); `0 B/tick` steady-state managed heap allocation on physics command/sync paths after warmup.
- **Memory:** Bounded per-world `TempAllocator` and Jolt body/pair/constraint caps via `PhysicsWorldConfig`; zero native leaks across 100 consecutive world create/destroy cycles.
- **Determinism (P0 Scope):** Same-platform, same-build exact repeatability via `CROSS_PLATFORM_DETERMINISTIC=ON`, `JobSystemSingleThreaded`, and deterministic command/output ordering. Cross-platform bit-exact lockstep is deferred to P5.
- **Portability:** Pure C++20/C11 CPU physics; zero Vulkan/RHI/Renderer/WSI coupling; Linux Stage 1 stays display-server-free per [ADR 0378](../adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md) D5.

## Proposed Design

```
GameLogic (pure managed: IPhysics3DModule, IGameContext.Physics3D)
        |  (value types / Span<T>, 0 B/tick steady state)
        v
Atlantis.Engine (FixedStepDriver: FixedPrePhysics -> FixedSimulation -> Physics3D.Step -> FixedPostPhysics)
        |  (quarantined [LibraryImport] in Native/)
        v
atlantis_runtime_capi v1.33 (standalone AtlantisPhysicsWorld*, no AtlantisRuntime*/Vulkan required)
        |  (private link)
        v
Atlantis::Physics (src/physics/, Core-only public API, handle table, batch pre-validation, sleep tracking)
        |  (private link)
        v
Jolt::Jolt v5.7.0 (MIT, FetchContent, CPU-only, CROSS_PLATFORM_DETERMINISTIC=ON, JobSystemSingleThreaded)
```

- **Euler/Quaternion boundary:** Native physics stores authoritative world position and unit quaternion `(x, y, z, w)`. Only when writing changed Dynamic poses back to `IWorldView.SetTransforms` does `Atlantis.Engine` convert quaternion -> ADR-0050 `Ry * Rx * Rz` Euler angles; Jolt never consumes Euler angles converted back from `IWorldView`.
- **Sleep-frame writeback:** `Atlantis::Physics` keeps the previous tick's active handle set and unions it with post-step active/teleported handles so bodies transitioning from awake -> sleeping emit one final pose with `JustSlept | IsSleeping`.

## Architectural Impact

- **Yes — Introduces a new third-party dependency (Jolt Physics `v5.7.0`, MIT), a new top-level native module (`src/physics/`, `Atlantis::Physics`), an additive standalone physics surface in `atlantis_runtime_capi` `v1.33`, a unified managed fixed-step driver with opt-in coexistence alongside legacy `PhysicsWorld`, and a narrow Stage 1 Linux dependency amendment to [ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md) D5.**
- Recorded in [ADR 0378](../adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md) (must reach `Accepted` before or during Human Review).

## Alternatives Considered

1. **Replace legacy `PhysicsWorld` / `CharacterController` directly in P0:** Rejected — breaks zero-native pure-managed unit tests, string-tagged `TriggerEvent` contracts, and locked replay baselines for `RuinsPrototype`/`RuinsAdventure`/`TimedRacing`/`Tidefront` before `CharacterVirtual` (P3) exists.
2. **Place Jolt directly inside `src/runtime/physics_host.*` without `src/physics/`:** Rejected — mixes Jolt into `RuntimeHost`'s rendering/platform link closure and prevents standalone C++ physics unit tests and future offline cooking tools from linking physics without Runtime/Vulkan.
3. **Require `AtlantisRuntime*` to own the physics world:** Rejected — forces zero-GPU `ReplayRunner` to initialize Vulkan or duplicate physics code in C#.
4. **Integrate PhysX or Bullet instead of Jolt:** Rejected — Jolt is MIT-licensed, modern C++17/20, deterministic-first, compact to build via `FetchContent` on Windows/Linux/Android, and already designated as the target kernel.

## Testing & Verification Plan

Maps directly to acceptance items **T1–T5** and **T9** (T6–T8 belong to P1–P3):

- **T1 (Zero-GPU Native Accuracy, `tests/physics/`):** No graphics device initialized. `1 m` cube dropped from center `y = 5 m` onto top-at-`y = 0` static floor rests at `y = 0.50 ± 0.02 m` with near-zero velocity after 600 steps; isolated `2 kg` body with zero gravity/damping receiving `4 N·s` impulse gains `2.0 m/s` velocity.
- **T2 (Lifecycle, Isolation & Fault Injection, `tests/physics/` + `tests/runtime/capi/`):** Dual interleaved worlds, 100 consecutive create/destroy cycles, stale/wrong-world handles, duplicate destroy, invalid extents/mass/NaN, capacity exhaustion, atomic command-batch failure index, and buffer-too-small `read_changes` reread without re-simulation; plus `module_boundary_tests.cpp` include scan and C11/C++/C# struct layout parity tests.
- **T3 (Fixed-Step Insertion & Lifecycle, `tests/csharp/Atlantis.Engine.Tests/`):** Plain `IGameModule` (+ `IPhysics3DPostStep`), `SystemGameModule` (normal + Profiler on), `0/1/4` fixed steps per render frame, pause/resume, scene switch/rollback, restart/exception; step count equals valid fixed tick count and post-physics reads current-step poses.
- **T4 (Deterministic Live vs Zero-GPU Replay, `examples/csharp/PhysicsPlayground/`):** 3x zero-GPU `ReplayRunner` runs + Live Vulkan `GameHost.Run` (`VVL = 0`) over 600 ticks (`stack_impulse.atlantis-replay.jsonl`), comparing poses/velocities/sleep flags in canonical key order and reporting first diverging tick/entity if any.
- **T5 (1,000-Box Stress Benchmark, `tests/csharp/Atlantis.Engine.Tests/`):** `10 × 10 × 10` box stack measuring warmup/fall/sleep `p50/p95/p99` sim & sync times, active counts, memory, boundary crossings, and `0 B/tick` steady-state managed allocations after warmup.
- **T9 (Legacy Regression & Multi-Platform):** `csharp: rules`, `project_model` (`1.33.`), legacy `RuinsPrototype`/`RuinsAdventure`/`TimedRacing`/`Tidefront` headless & live suites, Windows Debug+Release + relocated SDK + zero-SDK publish + performance gate (`--gate --applies`), Linux headless CI Tier 1 + Tier 3, and Android `arm64-v8a` NDK build.

## Risks & Open Questions

- **Risk — Jolt x86 SIMD portability & CRT mismatch:** Mitigated by explicit `USE_STATIC_MSVC_RUNTIME_LIBRARY=OFF` and locked `SSE4.1+SSE4.2` (no AVX2/F16C/FMADD) in `cmake/AtlantisJolt.cmake`.
- **Risk — Root `CMakeLists.txt` & `src/runtime/` edits trigger performance gate:** Mitigated by running `atlantis_runtime --gate --applies` (and `--gate --json` when applicable) and reporting physics benchmarks separately.
- **Risk — Android hardware availability:** If no physical ARM64 Android device is attached during P0 verification, cross-compilation/NDK linking of `libatlantis_runtime_capi.so` is verified and on-device step execution is explicitly reported as pending hardware verification.
- **Open verification at M1:** Confirm the exact SHA-256 of the Jolt `v5.7.0` commit archive (`cf16769bb0ede9c45d57d06068ff0689e9702f5c.tar.gz`) during CMake configure before locking the hash in `cmake/AtlantisJolt.cmake`.

## Out of Scope / Future Work

- P1 (Kinematic, Sphere/Capsule, materials, layer masks, Raycast/Sweep/Overlap, CCD, Contact & Trigger `IEventBus` events), P2 (Scene components, Editor Inspector, debug wireframes, ConvexHull/TriangleMesh/HeightField cooking), P3 (`CharacterVirtual` + `RuinsAdventure` migration), P4 (Joints/ragdoll/vehicles), and P5 (Multithreading, cross-platform lockstep, snapshots, batch AI worlds).
