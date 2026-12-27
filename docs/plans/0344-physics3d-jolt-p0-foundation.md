# Plan 0344: 3D Physics Foundation (P0 — Jolt Physics Core, C ABI v1.33 & Deterministic Replay)

- **Spec:** [Spec 0344](../specs/0344-physics3d-jolt-p0-foundation.md)
- **Status:** Approved
- **Author:** AI Agent
- **Joint Human Review:** Approved by human reviewer (slmao, 2026-12-28, [PR #771](https://github.com/slmao/Atlantis/pull/771) merged; M1–M7 implementation authorized)
- **Sync Note (2026-12-28):** After syncing with `origin/main` (PR #772 claimed C ABI `v1.33` for Spec 0343 filmic tone mapping; PR #770 fixed Android `-Werror`), the additive 3D physics C ABI minor version bumped from `v1.33` to `v1.34` with zero struct or behavioral change.

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Link [Spec 0344](../specs/0344-physics3d-jolt-p0-foundation.md) requirements and [ADR 0378](../adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md) decisions rather than restating them.

## Objective

Implement P0 of Atlantis's Jolt 3D physics integration: pinned CPU-only Jolt `v5.7.0` (`FetchContent`), Core-only `Atlantis::Physics` (`src/physics/`), standalone opaque `AtlantisPhysicsWorld*` over C ABI `v1.33`, opt-in managed `IPhysics3DModule` / `IGameContext.Physics3D` with unified fixed-step driving across Live and zero-GPU `ReplayRunner`, and the `PhysicsPlayground` sample + 1,000-box stress benchmark without regressing any legacy physics sample.

## Milestones / Task Breakdown

1. **M1 — Pinned Jolt Dependency & SDK License Staging (R1, ADR 0378 D1/D5):**
   - Add `cmake/AtlantisJolt.cmake` fetching Jolt `v5.7.0` (`cf16769bb0ede9c45d57d06068ff0689e9702f5c`, live-verified SHA-256) with deterministic CPU-only, dynamic-CRT, portable `SSE4.1+SSE4.2`/NEON options and `ATLANTIS_ENABLE_PHYSICS_JOLT` (default `ON`).
   - Wire `cmake/AtlantisJolt.cmake`, `add_subdirectory(src/physics)`, and `add_subdirectory(tests/physics)` into root `CMakeLists.txt`.
   - Stage Jolt MIT `LICENSE` in `cmake/AtlantisDistribution.cmake`, `cmake/stage_windows_sdk.cmake`, and `cmake/stage_linux_sdk.cmake`.
2. **M2 — `Atlantis::Physics` Native Module & Unit/Boundary Tests (R2, ADR 0378 D2):**
   - Implement `src/physics/` (`CMakeLists.txt`, public Core-only headers under `include/atlantis/physics/`, private Jolt runtime lifecycle & world implementation under `src/`): ref-counted Factory/type registry, per-world `PhysicsSystem` + `TempAllocatorImpl` + `JobSystemSingleThreaded`, generation-validated handles, `EntityRef` map, atomic pre-validated batch commands (`CreateBoxBody`, `DestroyBody`, `SetBodyEnabled`, `AddImpulse`, `Teleport`), tick-guarded `step()`, and sorted change readback including `JustSlept` writeback.
   - Implement `tests/physics/` (`module_boundary_tests.cpp` include scan, T1 drop/impulse accuracy, T2 dual-world 100x create/destroy + fault injection) registered under CTest label `physics3d`.
3. **M3 — Standalone C ABI `v1.33` & Layout Parity Tests (R3, ADR 0378 D3):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` `32u -> 33u` in `atlantis_runtime_capi.h` and add pure-C11 `AtlantisPhysicsWorld` structs/exports (`is_available`, `world_create`, `world_destroy`, `apply_commands`, `step`, `read_changes`).
   - Implement `src/runtime/capi/src/physics_capi.cpp` and privately link `Atlantis::Physics` in `src/runtime/capi/CMakeLists.txt`.
   - Extend `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}` (C11 compile, struct layout, standalone world creation without `AtlantisRuntime*`, command failure index, buffer-too-small non-resimulating reread) and update `tests/tools/project_model/project_model_tests.cpp` (`1.33.`).
4. **M4 — Managed `Atlantis.Engine` Coexistence & Unified Fixed-Step Driver (R4, ADR 0378 D4):**
   - Add quarantined P/Invoke declarations and unmanaged structs in `src/csharp/Atlantis.Engine/Native/{NativePhysicsMethods,NativePhysicsTypes,NativePhysicsBridge}.cs`.
   - Add public `Physics3DTypes.cs` (`Physics3DWorldConfig`, `Physics3DBodyHandle`, `BoxBodyCreateDesc`, `Physics3DBodyState`, `IPhysics3DView`, `IPhysics3DModule`, `IPhysics3DPostStep`, `DisabledPhysics3DView`), expose `IGameContext.Physics3D`, and implement reusable zero-alloc command/change buffers + quaternion-to-ADR-0050-Euler Dynamic writeback.
   - Extract shared internal fixed-step driver used by `GameHost.RunLiveFixedTickPhase`, `GameHost.RunFixedTickPhase`, and `ReplayRunner.RunHeadlessCore`; insert physics step in `SystemScheduler.RunFixedTick` (normal & Profiler paths) between `FixedSimulation` and `FixedPostPhysics`, and handle scene switch/teardown/error diagnostics.
   - Add C# layout parity and T3 scheduling/pause/restart/zero-alloc tests to `tests/csharp/Atlantis.Engine.Tests/` (`physics3d` CTest label).
5. **M5 — `PhysicsPlayground` Sample, Replay Parity & 1,000-Box Stress (R5):**
   - Create `examples/csharp/PhysicsPlayground/` (`atlantis.project.json`, scene assets, `GameLogic`, `Launcher`, committed `replays/stack_impulse.atlantis-replay.jsonl`).
   - Register CTests in `tests/csharp/CMakeLists.txt` for T4 (`physics3d` zero-GPU 3x determinism + `physics3d;gpu` Live vs zero-GPU 600-step state match) and T5 (`physics3d` 1,000-box `10x10x10` stress benchmark reporting timing/memory/allocations).
6. **M6 — Full Verification, Multi-Platform & Performance Gate (R6):**
   - Run Windows Debug & Release suites (`tests/physics`, `tests/runtime/capi`, `tests/tools/project_model`, `csharp: rules`, `physics3d` zero-GPU & Live Fatal-VVL `VVL = 0`, T9 legacy suites including `RuinsPrototype`/`RuinsAdventure`/`TimedRacing`/`Tidefront`).
   - Build and test relocated `atlantis_windows_sdk_dist` (verify `third_party/JoltPhysics/LICENSE`, `PhysicsPlayground` build/replay/publish, and zero-SDK execution).
   - Verify Android `arm64-v8a` NDK build/link of `libatlantis_runtime_capi.so` (and on-device step if device attached; otherwise record cross-compile scope explicitly).
   - Check performance gate applicability (`git diff --name-only origin/main... | atlantis_runtime --gate --applies`) and run `--gate --json` if applicable.
   - Verify Linux headless build/tests via CI (`linux-ci.yml` Tier 1 + Tier 3 + `FETCHCONTENT_BASE_DIR` cache) and WSL2 if available locally.
7. **M7 — Governance/Architecture Docs & Review-Ready PR:**
   - Update `docs/architecture/module_boundaries.md` (add **Atlantis Physics** section), `docs/specs/README.md`, `AGENTS.md` (reference [ADR 0378](../adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md) D5 narrow Linux Stage 1 Jolt CPU allowance), and `tools/ci/linux/check_docs_hygiene.sh`. Open PR without merging.

## Files / Modules Touched (expected)

- **Build & Packaging:** `CMakeLists.txt`, `cmake/AtlantisJolt.cmake` (new), `cmake/AtlantisDistribution.cmake`, `cmake/stage_windows_sdk.cmake`, `cmake/stage_linux_sdk.cmake`
- **Native Physics Module (new):** `src/physics/CMakeLists.txt`, `src/physics/include/atlantis/physics/*.h`, `src/physics/src/*.cpp`
- **C ABI:** `src/runtime/capi/CMakeLists.txt`, `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/{runtime_capi,physics_capi}.cpp`
- **Managed Engine:** `src/csharp/Atlantis.Engine/{Physics3DTypes,Physics3DHost,Interfaces,GameHost,InputReplay,SystemScheduler}.cs`, `src/csharp/Atlantis.Engine/Native/{NativePhysicsMethods,NativePhysicsTypes,NativePhysicsBridge}.cs`
- **Sample (new):** `examples/csharp/PhysicsPlayground/{atlantis.project.json,assets/**,replays/stack_impulse.atlantis-replay.jsonl,src/**}`
- **Tests:** `tests/physics/{CMakeLists.txt,module_boundary_tests.cpp,physics_world_tests.cpp}` (new), `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}`, `tests/tools/project_model/project_model_tests.cpp`, `tests/csharp/{CMakeLists.txt,Atlantis.Engine.Tests/**}`
- **Docs (at M7):** `AGENTS.md`, `docs/architecture/module_boundaries.md`, `docs/specs/README.md`

## Sequencing & Dependencies

`M1 (Jolt FetchContent)` -> `M2 (Atlantis::Physics + T1/T2)` -> `M3 (C ABI v1.33 + C11/CAPI tests)` -> `M4 (Atlantis.Engine + fixed-step unification + T3)` -> `M5 (PhysicsPlayground + T4/T5)` -> `M6 (Multi-platform, SDK, T9 legacy, perf gate)` -> `M7 (Docs & PR)`.

## Verification Checklist

- [x] **T1 — Zero-GPU native accuracy:** `tests/physics` 1 m drop (`0.50 ± 0.02 m` @ 600 steps) and `2 kg` / `4 N·s` impulse (`2.0 m/s`), zero Vulkan device created.
- [x] **T2 — Lifecycle, boundary & C ABI safety:** `tests/physics` boundary include scan clean; dual-world & 100x create/destroy leak-free; invalid handles/NaN/capacity errors return deterministic failure index without partial mutation; C11/C++/C# struct layout parity passes; `read_changes` buffer-too-small rereads without re-simulating.
- [x] **T3 — Fixed-step scheduling & lifecycle:** Plain `IGameModule`, `SystemGameModule` (normal + Profiler), `0/1/4` steps/frame, pause/resume, scene switch/rollback, restart/exception verified with exact tick counts and post-physics pose visibility.
- [x] **T4 — Live vs zero-GPU replay parity:** `PhysicsPlayground` 600-tick replay (`stack_impulse.atlantis-replay.jsonl`) matches identically across 3x zero-GPU `ReplayRunner` runs and Live Vulkan `GameHost.Run` (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`).
- [x] **T5 — 1,000-box stress benchmark:** `10 × 10 × 10` stack reports warmup/fall/sleep `p50/p95/p99` timings, active counts, memory, boundary crossings, and `0 B/tick` steady-state managed allocations after warmup.
- [x] **T9 — Legacy preservation & governance:** `csharp: rules`, `project_model` (`1.34.`), `RuinsPrototype`, `RuinsAdventure`, `TimedRacing` headless, and `Tidefront` headless suites pass without modifying legacy replay baselines; legacy modules require no Jolt library load (`timed-racing-live` reproduces identically as a pre-existing base failure on unmodified `main`).
- [x] **Multi-platform & packaging:** Windows Debug/Release + relocated SDK (`third_party/JoltPhysics/LICENSE`) + zero-SDK publish pass; Android `arm64-v8a` NDK full build & link of `libatlantis_runtime_capi.so` (all 7 `atlantis_physics_*` symbols exported) passes with 0 warnings/errors (on-device execution pending hardware); Linux x64 GCC 13 + Mesa `lavapipe` Fatal-VVL passes locally in WSL2 and gated on GitHub Actions CI; performance gate & docs hygiene verified.

## Rollback Plan

Revert the PR commit(s) cleanly: P0 is strictly additive (`src/physics/`, `cmake/AtlantisJolt.cmake`, `PhysicsPlayground`, `IPhysics3DModule` / `IGameContext.Physics3D`, C ABI `v1.33`). Existing `PhysicsWorld`, `CharacterController`, `BoxCollider`, `TriggerBox`, C ABI `v1.11`–`v1.32`, and all legacy samples revert to their pre-change paths with zero data migration needed; projects opting into `IPhysics3DModule` fail cleanly on rollback due to missing ABI `v1.33` / physics symbols.

## Definition of Done

Follows [definition-of-done.md](../process/definition-of-done.md) with one explicit P0 delta: cross-platform bit-exact lockstep across Windows/Linux/Android is deferred to P5 (P0 verifies same-platform, same-build exact reproducibility on each verified platform).
