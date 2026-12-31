# Plan 0361: 3D Physics Multithreading, State Snapshots, Cross-Platform Determinism & Batched AI Worlds (P5)

- **Spec:** [Spec 0361](../specs/0361-physics3d-p5-threading-snapshots-and-batch-ai.md)
- **Status:** Approved
- **Author:** AI Agent
- **Joint Human Review:** Approved ([PR #801](https://github.com/slmao/Atlantis/pull/801)); M1–M5 implemented & verified on `feature/0361-physics3d-p5-threading-snapshots-and-batch-ai` (additive C ABI landed at `v1.45` after [PR #798](https://github.com/slmao/Atlantis/pull/798) claimed `v1.44`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Link [Spec 0361](../specs/0361-physics3d-p5-threading-snapshots-and-batch-ai.md) requirements and [ADR 0395](../adr/0395-physics3d-p5-multithreading-snapshots-determinism-and-batch-worlds.md) decisions rather than restating them.

## Objective

Implement P5 of Atlantis's Jolt 3D physics stack: opt-in intra-world `JPH::JobSystemThreadPool` multithreading with canonical contact reconciliation, versioned `APSN` v1 binary state snapshots (`PhysicsSystem` + `CharacterVirtual` + Atlantis wrapper/reconciler state) with atomic topology-validated rollback, canonical 64-bit state digest + provenance descriptor + committed Windows/Linux cross-platform golden verification, inter-world parallel `PhysicsWorldBatch` arena (`1..256` worlds), and additive standalone zero-GPU C ABI `v1.44` (11 exports) + managed `Atlantis.Engine` bindings (`0 B/tick` steady-state).

## Milestones / Task Breakdown

1. **M1 — Native `Atlantis::Physics` Threading, `APSN` v1 Snapshots, Digest & `PhysicsWorldBatch` (`src/physics/`, `tests/physics/`, Spec R1–R4, ADR 0395 D1–D4):**
   - Extend `src/physics/include/atlantis/physics/{physics_types,physics_world}.h` with `PhysicsWorldConfig::workerThreadCount` (`0` default, `kAutoWorkerThreads`), `PhysicsDeterminismInfo`, `SnapshotInfo`, `saveSnapshot`, `restoreSnapshot`, `computeStateDigest`, `getDeterminismInfo`, `queryBuildDeterminismInfo`, and add `src/physics/include/atlantis/physics/physics_batch.h` (`PhysicsBatchConfig`, `PhysicsWorldBatch`).
   - Add `src/physics/src/snapshot_and_digest.{h,cpp}` (`APSN` v1 binary framing, 64-bit FNV-1a checksum/topology/state digest with `-0.0f` canonicalization, `PhysicsSystem` + `CharacterVirtual` + Atlantis wrapper/reconciler save & atomic restore) and `src/physics/src/physics_batch.cpp` (persistent worker pool, selective `activeMask` parallel step, parallel `restoreSnapshots`, `computeDigests`).
   - Update `src/physics/src/contact_reconciler.h` (canonical raw-contact sort + state export/restore helpers), `src/physics/src/physics_world.cpp` (`JPH::JobSystem` polymorphism with opt-in `JobSystemThreadPool`, friend batch worker hooks, snapshot/digest wiring), and `src/physics/CMakeLists.txt` (new TUs + private `Threads::Threads`).
   - Add T12a/T12c native tests in `tests/physics/physics_p5_tests.cpp` and commit `tests/physics/cross_platform_determinism_golden.json`; verify `module_boundary_tests.cpp` clean.
2. **M2 — Additive C ABI `v1.44` (`src/runtime/capi/`, `tests/runtime/capi/`, `tests/tools/project_model/`, Spec R5, ADR 0395 D5):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` `43u -> 44u` (or next free additive minor `1.N`) in `atlantis_runtime_capi.h` while freezing `v1.34`–`v1.43`.
   - Append opaque `AtlantisPhysicsBatch`, 3 zero-implicit-padding C11 structs (`AtlantisPhysicsWorldConfigV2`, `AtlantisPhysicsDeterminismInfoV1`, `AtlantisPhysicsBatchConfigV1`), and 11 standalone zero-GPU exports (`atlantis_physics_world_create_v2`, `atlantis_physics_get_determinism_info`, `atlantis_physics_world_compute_digest`, `atlantis_physics_snapshot_{save,restore}`, `atlantis_physics_batch_{create,destroy,get_world,step,compute_digests,restore_snapshots}`; 45 `atlantis_physics_*` exports total) with `ownedByBatch` destroy guard in `physics_capi.cpp`.
   - Extend `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}` and update `tests/tools/project_model/project_model_tests.cpp` (`1.44.`).
3. **M3 — Managed `Atlantis.Engine` Snapshots, Multithreading & `Physics3DBatchRunner` (`src/csharp/`, Spec R5, ADR 0395 D5):**
   - Extend `Native/NativePhysics{Types,Methods,Bridge}.cs` (`RequiredP5AbiMinor = 44u`, struct layout parity, `world_create_v2` fallback when `WorkerThreadCount > 0`, snapshot & batch P/Invokes).
   - Extend `Physics3DTypes.cs` (`Physics3DConfig.WorkerThreadCount`, `Physics3DDeterminismInfo`, `IPhysics3DView` `ComputeStateDigest`/`GetDeterminismInfo`/`SaveSnapshot`/`RestoreSnapshot`) and `Physics3DHost.cs` (snapshot save/restore refreshing managed state & caches cleanly).
   - Add `src/csharp/Atlantis.Engine/Physics3DBatchRunner.cs` (`Physics3DBatchConfig`, `Physics3DBatchRunner` wrapping `AtlantisPhysicsBatch*` for zero-GPU parallel AI world stepping, selective mask stepping, digest readback, and instant batch snapshot episode reset at `0 B/tick` steady-state allocation).
4. **M4 — T12 Cross-Platform Golden, Benchmarks & T9 Multi-Platform Verification (`tests/csharp/`, Spec R1–R5):**
   - Add `tests/csharp/Atlantis.Engine.Tests/Physics3DP5Tests.cs` and CTest `csharp: engine physics3d-p5-threading-snapshots-and-batch` (`csharp;physics3d`) verifying 0T vs 4T parity, 1,000-box ST vs MT latency log, snapshot rewind & counterfactual branching, 32-world `Physics3DBatchRunner` parallel rollout + instant snapshot reset + `0 B/tick` steady-state allocation, and cross-platform golden digest match.
   - Verify Windows Release (+ Debug native `physics:*`) + relocated SDK (`v1.44.0`), Linux x64 WSL2 + CI (`GCC 13 -Werror`, `lavapipe` Fatal-VVL, verifying identical `cross_platform_determinism_golden.json` digest across MSVC and GCC 13!), Android `arm64-v8a` P5 compile & 45 `atlantis_physics_*` exports, T9 P0–P4B & untouched legacy suites (`editor_app`, `csharp: rules`, `RuinsPrototype`, `RuinsAdventure`, `TimedRacing` headless, `Tidefront` headless), and performance gate applicability check.
5. **M5 — Governance/Architecture Docs & Review-Ready PR:**
   - Update `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and Spec 0361 / ADR 0395 / Plan 0361 status/checklists; verify doc hygiene and open PR without merging.

## Files / Modules Touched (expected)

- **Native Physics (`src/physics/`):** `CMakeLists.txt`, `include/atlantis/physics/{physics_types,physics_world}.h`, `include/atlantis/physics/physics_batch.h` (new), `src/{contact_reconciler.h,physics_world.cpp}`, `src/snapshot_and_digest.{h,cpp}` (new), `src/physics_batch.cpp` (new)
- **C ABI (`src/runtime/capi/`):** `include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/physics_capi.cpp`
- **Managed Engine (`src/csharp/`):** `Atlantis.Engine/{Physics3DTypes.cs,Physics3DHost.cs,Physics3DBatchRunner.cs (new),Native/NativePhysics{Types,Methods,Bridge}.cs}`
- **Tests:** `tests/physics/{CMakeLists.txt,physics_p5_tests.cpp (new),cross_platform_determinism_golden.json (new)}`, `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}`, `tests/tools/project_model/project_model_tests.cpp`, `tests/csharp/{CMakeLists.txt,Atlantis.Engine.Tests/{Program.cs,Physics3DP5Tests.cs (new)}}`
- **Docs (at M5):** `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/{specs,plans}/0361-physics3d-p5-threading-snapshots-and-batch-ai.md`, `docs/adr/0395-physics3d-p5-multithreading-snapshots-determinism-and-batch-worlds.md`

## Sequencing & Dependencies

`M1 (Native Threading, APSN v1 Snapshots, Digest & PhysicsWorldBatch)` -> `M2 (C ABI v1.44)` -> `M3 (Atlantis.Engine Snapshots & Physics3DBatchRunner)` -> `M4 (T12 Cross-Platform Golden, Benchmarks & T9 Multi-Platform)` -> `M5 (Docs & PR)`.

## Verification Checklist

- [x] **T12a — Native Threading, Snapshots & Batch (`tests/physics/`):** 0T vs 4T bit-exact parity + 1,000-box ST/MT timing report; `APSN` v1 snapshot save/restore across bodies, characters, breakable joints, ragdolls, vehicles, and contact/trigger events + atomic corruption/topology-mismatch refusal; `PhysicsWorldBatch` (16–32 worlds, selective `activeMask`, parallel `restoreSnapshots`, 0T vs 4T bit-exact parity, throughput report); `module_boundary_tests.cpp` clean.
- [x] **T12b — C ABI `v1.45` (`tests/runtime/capi/`, `tests/tools/`):** Strict C11 layout/compile checks for 3 new structs & 45 `atlantis_physics_*` exports; frozen `v1.34`–`v1.44` pass; standalone zero-GPU `v1.45` threading + snapshot + batch test (including `ownedByBatch` destroy guard); `project_model` `1.45.` ABI probe.
- [x] **T12c — Cross-Platform Determinism Golden (`tests/physics/cross_platform_determinism_golden.json`):** 240-tick multi-feature canonical scenario digest verified bit-for-bit across Windows x64 MSVC (Debug & Release, 0T/4T) and Linux x64 GCC 13 (Release, 0T/4T, local WSL2; GitHub Linux CI runs on PR).
- [x] **T12d — Managed `Atlantis.Engine` & AI Batch (`tests/csharp/`):** `Physics3DConfig.WorkerThreadCount` 0T vs 4T parity, `IPhysics3DView` snapshot rewind & counterfactual branching parity, `Physics3DBatchRunner` 32-world parallel rollout + instant snapshot reset + `0 B/tick` steady-state managed allocation.
- [x] **T9 — P0–P4B & legacy preservation:** All P0–P4B (`-L physics3d`), `editor_app`, `csharp: rules`, and untouched legacy samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing` headless, `Tidefront` headless) remain green with 0 diff on existing samples, Editor, shaders, RHI, or NuGet packages.
- [x] **Multi-platform, packaging & gate:** Windows Release (+ Debug native `physics:*`) + relocated SDK (`v1.45.0`), Linux x64 GCC 13 + `lavapipe` Fatal-VVL (local WSL2; GitHub Linux CI runs on PR), Android `arm64-v8a` P5 targets & 45 `atlantis_physics_*` exports (on-device execution pending hardware), performance gate applicability & docs hygiene verified.

## Rollback Plan

Revert the P5 PR commit(s) cleanly: C ABI `v1.44` is strictly additive over `v1.43`, default `workerThreadCount == 0` preserves single-threaded behavior, and zero scene formats, Editor schemas, shaders, or existing samples are modified.

## Definition of Done

Follows [definition-of-done.md](../process/definition-of-done.md). Cross-platform bit-exact determinism is upgraded from P0–P4B's same-platform scope to **Windows x64 MSVC + Linux x64 GCC 13 verified bit-exact lockstep** (Android ARM64 NEON runtime verification remains pending physical hardware CI).
