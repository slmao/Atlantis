# Spec 0361: 3D Physics Multithreading, State Snapshots, Cross-Platform Determinism & Batched AI Worlds (P5)

- **Status:** Approved
- **Author:** AI Agent
- **Created:** 2026-12-31
- **Related Plan(s):** [Plan 0361](../plans/0361-physics3d-p5-threading-snapshots-and-batch-ai.md)
- **Approval:** Joint Spec 0361 + ADR 0395 + Plan 0361 human sign-off ([PR #801](https://github.com/slmao/Atlantis/pull/801); additive C ABI landed at `v1.45` after [PR #798](https://github.com/slmao/Atlantis/pull/798) claimed `v1.44`)
- **Related ADR(s):** [ADR 0395](../adr/0395-physics3d-p5-multithreading-snapshots-determinism-and-batch-worlds.md); builds on [Spec 0344](0344-physics3d-jolt-p0-foundation.md), [Spec 0348](0348-physics3d-p1-gameplay-core.md), [Spec 0350](0350-physics3d-p2-scene-assets-and-editor.md), [Spec 0354](0354-physics3d-p3-character-controller.md), [Spec 0356](0356-physics3d-p4a-joints-and-constraints.md), [Spec 0359](0359-physics3d-p4b-ragdoll-and-vehicle-constraint.md), [ADR 0378](../adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md), [ADR 0382](../adr/0382-physics3d-p1-filtering-queries-and-deterministic-events.md), [ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md), [ADR 0388](../adr/0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md), [ADR 0390](../adr/0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md), and [ADR 0393](../adr/0393-physics3d-p4b-ragdoll-hierarchy-wheeled-vehicle-and-step-hooks.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Delivers **P5 (Multithreading, State Snapshots, Cross-Platform Determinism & Batched AI Worlds)** completing the P0–P5 Jolt `v5.7.0` 3D physics roadmap: adds opt-in intra-world `JPH::JobSystemThreadPool` multithreading with thread-order-invariant contact reconciliation, versioned binary `APSN` v1 state snapshots (`PhysicsSystem::SaveState` + `CharacterVirtual::SaveState` + Atlantis wrapper/reconciler state) with atomic topology-checked rollback, canonical padding-free 64-bit state digests + build provenance metadata empirically verified across Windows x64 MSVC and Linux x64 GCC 13, an inter-world parallel `PhysicsWorldBatch` arena (`1..256` independent worlds with instant batch snapshot reset for headless AI playtest/RL rollouts), and additive standalone zero-GPU **C ABI `v1.44`** (11 exports) + managed `Atlantis.Engine` bindings (`0 B/tick` steady-state allocation). Zero Editor, GPU, shader, RHI, `RuntimeApplication`, or NuGet changes.

## Motivation / Problem Statement

P0–P4B ([PR #773](https://github.com/slmao/Atlantis/pull/773), [PR #776](https://github.com/slmao/Atlantis/pull/776), [PR #782](https://github.com/slmao/Atlantis/pull/782), [PR #788](https://github.com/slmao/Atlantis/pull/788), [PR #793](https://github.com/slmao/Atlantis/pull/793), [PR #797](https://github.com/slmao/Atlantis/pull/797)) completed single-threaded rigid bodies, queries, scene/Editor tooling, characters, joints, ragdolls, and wheeled vehicles, leaving four specialized capabilities explicitly deferred to P5:

- **Single-world CPU scaling:** Large rigid-body scenes (`1,000+` dynamic bodies) are bound to `JobSystemSingleThreaded` on a single core.
- **Instant rewind & branching:** Replay seeking, rollback debugging, and AI tree search cannot save and restore full Jolt + Atlantis simulation state without recreating the world and re-simulating from tick 0.
- **Cross-platform lockstep evidence:** P0–P4B verified same-platform reproducibility only; Atlantis lacks a canonical cross-platform state digest, provenance descriptor, and Windows MSVC vs Linux GCC empirical lockstep gate.
- **High-throughput parallel AI rollouts:** Stepping dozens of independent headless physics worlds sequentially underutilizes multi-core hosts and incurs per-world P/Invoke chatter during Phase 02/03 AI playtest and training workloads.

## Goals

- Add opt-in `workerThreadCount` (`0` = default `JobSystemSingleThreaded`, `1..16` = `JobSystemThreadPool`) on `PhysicsWorldConfig` with thread-order-invariant contact reconciliation and bit-exact 0T vs 4T simulation parity plus measured multi-core speedup on 1,000+ bodies.
- Implement versioned binary `APSN` v1 state snapshot save/restore covering Jolt `PhysicsSystem`, all `CharacterVirtual` instances, Atlantis wrapper/handle metadata (including joint break state & `disabledBodyPairs_`), and `ContactTriggerReconciler` sets with atomic topology-hash validation and bit-exact post-restore parity.
- Implement canonical 64-bit FNV-1a `computeStateDigest()`, `PhysicsDeterminismInfo` provenance reporting, and a committed cross-platform 240-tick multi-feature golden digest verified across Windows x64 MSVC (Debug & Release, 0T/4T) and Linux x64 GCC 13 (Release, 0T/4T, local WSL2 + CI).
- Implement `PhysicsWorldBatch` (`1..256` independent single-threaded `PhysicsWorld`s stepped in parallel across `0..16` persistent C++20 worker threads) with selective active-mask stepping, batched digests, and parallel batch snapshot reset guaranteed bit-identical to sequential stepping.
- Expose additive standalone zero-GPU **C ABI `v1.44`** (or next free minor `1.N`; 11 exports, 45 `atlantis_physics_*` exports total; `v1.34`–`v1.43` frozen) and managed `Atlantis.Engine` `IPhysics3DView` + `Physics3DBatchRunner` APIs (`0 B/tick` steady-state managed allocation).

## Non-Goals

- Changing the default single-threaded mode (`workerThreadCount == 0`) or breaking any existing P0–P4B or legacy C# sample behavior.
- Networked client-server rollback protocol, delta compression, or structural create/destroy journaling across snapshots (snapshots validate identical world topology via `topologyHash`).
- GPU physics compute backends (`JPH_USE_VK`/`DX12`/`MTL`), custom Atlantis job system replacement, Editor UI panels, scene component additions, or new third-party dependencies / NuGet packages.
- Unverified claims of Android ARM64 hardware lockstep (ARM64 compiles & exports all 45 symbols; cross-architecture ARM64 runtime verification remains pending physical device access).

## Requirements

### Functional

- **R1 — Opt-In Intra-World Multithreading & Order-Invariant Reconciliation (`Atlantis::Physics`, [ADR 0395](../adr/0395-physics3d-p5-multithreading-snapshots-determinism-and-batch-worlds.md) D1):**
  - Extend `PhysicsWorldConfig` with `uint32_t workerThreadCount = 0u` (`0` = `JobSystemSingleThreaded`; `1..16` = `JobSystemThreadPool(JPH::cMaxPhysicsJobs, JPH::cMaxPhysicsBarriers, workerThreadCount)`; `kAutoWorkerThreads = 0xFFFFFFFFu` resolves to `clamp(hwConcurrency - 1, 1, 16)`; any other value `> 16` fails atomically with `InvalidArgument`).
  - Canonicalize raw `ContactListener` callback arrival order inside `ContactTriggerReconciler::reconcileStep` before deduplication so multi-thread callback scheduling produces bit-exact identical contacts, triggers, and poses compared to `workerThreadCount == 0`.
  - Keep all `PhysicsWorld` external APIs owner-thread-checked; `JobSystemThreadPool` workers run strictly inside `PhysicsSystem::Update` and join before `step()` returns.
- **R2 — Versioned `APSN` v1 State Snapshots & Atomic Rollback (`Atlantis::Physics`, [ADR 0395](../adr/0395-physics3d-p5-multithreading-snapshots-determinism-and-batch-worlds.md) D2):**
  - Add `PhysicsWorld::saveSnapshot(std::span<std::uint8_t> outBuffer, std::uint32_t& outRequiredBytes)` (supports empty buffer size query and `BufferTooSmall` reread without mutating simulation state) and `PhysicsWorld::restoreSnapshot(std::span<const std::uint8_t> snapshot)`.
  - Encode a 64-byte little-endian `APSN` v1 header (`magic`, `formatVersion = 1`, `headerSize`, `flags`, `topologyHash`, `stepCount`, `lastTickIndex`, `hasStepped`, `stateDigest`, `joltPayloadBytes`, `characterPayloadBytes`, `atlantisPayloadBytes`, `payloadChecksum`) followed by: (1) `PhysicsSystem::SaveState(..., EStateRecorderState::All)`, (2) slot-ordered `CharacterVirtual::SaveState(...)`, and (3) Atlantis wrapper state (`wasActive`/`enabled`, character jump/coyote/ground state, joint `broken`/`activeDisabledPair` + `disabledBodyPairs_` sync, ragdoll `mode`/`inPhysicsSystem`, and `ContactTriggerReconciler` active contact/trigger tables).
  - Pre-validate header, bounds, checksum, and `topologyHash` before mutating any live state; reject corrupt, truncated, or structurally divergent snapshots atomically with `InvalidArgument` while preserving the existing world intact.
  - Clear unstepped pending commands/controls, refresh all cached readback buffers, and clear `lastEvents` on successful restore so subsequent steps match the original run bit-for-bit (including `Contact`/`Trigger`/`JointBroken` events).
- **R3 — Canonical State Digest, Provenance Metadata & Cross-Platform Golden Verification (`Atlantis::Physics`, [ADR 0395](../adr/0395-physics3d-p5-multithreading-snapshots-determinism-and-batch-worlds.md) D3):**
  - Add `PhysicsWorld::computeStateDigest()` producing a padding-free, little-endian 64-bit FNV-1a digest over slot-sorted live bodies, characters, joints, ragdolls, vehicles, and `lastEvents` (canonicalizing IEEE-754 `-0.0f` to `+0.0f`).
  - Add `PhysicsWorld::getDeterminismInfo()` (and static `queryBuildDeterminismInfo()`) reporting Jolt version `5.7.0`, pinned commit SHA `cf16769bb0ede9c45d57d06068ff0689e9702f5c`, `crossPlatformDeterministic`, `doublePrecision`, effective `workerThreadCount`, `compilerId`, `targetArch`, and `buildConfig`.
  - Commit a deterministic 240-tick multi-feature golden digest fixture (`tests/physics/cross_platform_determinism_golden.json`) covering rigid box stacks, rotated shapes, hinge joint, character on moving platform, 4-wheel vehicle, and ragdoll impulse collapse; verify bit-exact parity across Windows x64 MSVC (Debug & Release, 0T/4T) and Linux x64 GCC 13 (Release, 0T/4T, WSL2 + CI).
- **R4 — Inter-World Parallel `PhysicsWorldBatch` Arena (`Atlantis::Physics`, [ADR 0395](../adr/0395-physics3d-p5-multithreading-snapshots-determinism-and-batch-worlds.md) D4):**
  - Add `PhysicsWorldBatch` (`src/physics/include/atlantis/physics/physics_batch.h`) owning `1..256` independent `PhysicsWorld` instances (internally forced to `workerThreadCount = 0` to prevent nested thread oversubscription) and a reusable C++20 `std::thread` worker pool (`batchWorkerThreads` in `0..16`, `0` = sequential reference).
  - Enforce batch owner-thread checks on all external calls; `stepBatch(fixedDt, tickIndex, activeMask)` dispatches active worlds onto batch workers and joins synchronously before returning via an internal friend `PhysicsWorld::stepFromBatchWorker(...)`.
  - Provide `world(index)`, `computeDigests(outDigests)`, and `restoreSnapshots(snapshots)` (parallel per-world atomic snapshot reset for instant RL/playtest episode resets) with bit-exact parity between `batchWorkerThreads == 0` and `batchWorkerThreads > 0`.
- **R5 — Additive Standalone C ABI `v1.44` & Managed `Atlantis.Engine` Integration (`src/runtime/capi/`, `src/csharp/`, [ADR 0395](../adr/0395-physics3d-p5-multithreading-snapshots-determinism-and-batch-worlds.md) D5):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `44u` (or next free minor `1.N`; freeze `v1.34`–`v1.43`). Add opaque `AtlantisPhysicsBatch`, 3 zero-implicit-padding C11 structs (`AtlantisPhysicsWorldConfigV2`, `AtlantisPhysicsDeterminismInfoV1`, `AtlantisPhysicsBatchConfigV1`), and 11 standalone zero-GPU exports (`atlantis_physics_world_create_v2`, `atlantis_physics_get_determinism_info`, `atlantis_physics_world_compute_digest`, `atlantis_physics_snapshot_save`, `atlantis_physics_snapshot_restore`, `atlantis_physics_batch_create`, `atlantis_physics_batch_destroy`, `atlantis_physics_batch_get_world`, `atlantis_physics_batch_step`, `atlantis_physics_batch_compute_digests`, `atlantis_physics_batch_restore_snapshots` — 45 `atlantis_physics_*` exports total).
  - Extend `Atlantis.Engine`: additive `WorkerThreadCount` (default `0`) on `Physics3DConfig`, `RequiredP5AbiMinor = 44u` layout/ABI validation, `ComputeStateDigest()`, `GetDeterminismInfo()`, `SaveSnapshot(...)`, and `RestoreSnapshot(...)` on `IPhysics3DView` / `Physics3DHost`, plus `Physics3DBatchRunner` (`IDisposable`) wrapping `AtlantisPhysicsBatch*` for headless multi-world AI rollout and instant snapshot reset with `0 B/tick` steady-state managed allocation.

### Non-functional

- **Performance:** Measure and report wall-clock p50/p95 step latency for `workerThreadCount = 0` vs `4` on the 1,000-box active collapse stress scene and throughput (`world-steps/sec`) for 32 parallel batch worlds (`batchWorkerThreads = 0` vs `4`); `0 B/tick` steady-state managed heap allocation across both single-world snapshot-restore loops and 32-world batch stepping.
- **Memory:** Reusable per-world `StateRecorderImpl` / byte scratch buffers in C++ and caller-owned byte spans in C#; zero per-tick thread creation or destruction inside `JobSystemThreadPool` or `PhysicsWorldBatch`.
- **Portability:** Strict Core-only boundary on `Atlantis::Physics` (zero `<Jolt/...>` or OS headers in `src/physics/include/`); builds warning-free on Windows MSVC, Linux GCC 13 `-Werror`, and Android `arm64-v8a` Clang 21; zero GPU/Vulkan requirement for all P5 features.
- **Compatibility:** Existing P0–P4B tests, C ABI `v1.34`–`v1.43`, Editor App, and all legacy/P0–P4B samples remain 100% untouched and green.

## Proposed Design

- **Intra-world threading (`physics_world.cpp`):** Replace `std::unique_ptr<JPH::JobSystemSingleThreaded>` with `std::unique_ptr<JPH::JobSystem>`, instantiating `JobSystemThreadPool` only when `workerThreadCount > 0`. Canonicalize `addedAndPersisted` contact snapshots in `ContactTriggerReconciler` prior to deduplication so worker callback arrival order never affects results.
- **Snapshots & digests (`src/physics/src/snapshot_and_digest.{h,cpp}`):** Dedicated internal module implementing deterministic `APSN` v1 binary framing, 64-bit FNV-1a checksum/topology/state digest helpers (IEEE-754 `-0.0f` canonicalization), `PhysicsSystem` + `CharacterVirtual` + Atlantis wrapper/reconciler serialization, and atomic pre-validated restoration.
- **Batched parallel AI worlds (`src/physics/src/physics_batch.cpp`):** Dedicated `PhysicsWorldBatch` managing `N` independent `PhysicsWorld` instances (`workerThreadCount = 0`) and a persistent `std::thread` pool woken per `stepBatch`/`restoreSnapshots` call via `std::mutex` + `std::condition_variable` + generation counter (avoiding spin-wait CPU burn), dispatching worlds dynamically with atomic work indices and joining before returning.
- **C ABI & C# (`physics_capi.cpp`, `Atlantis.Engine`):** Expose borrowed non-owning `AtlantisPhysicsWorld*` pointers from `atlantis_physics_batch_get_world(batch, index)` (valid until `atlantis_physics_batch_destroy`, refused if passed to `atlantis_physics_world_destroy` via an `ownedByBatch` flag!) so batch worlds reuse 100% of existing P0–P4B command, query, character, joint, ragdoll, and vehicle exports with zero duplicated C ABI surface.

## Architectural Impact

**Yes — introduces an opt-in multi-threaded execution model inside `Atlantis::Physics` (intra-world `JobSystemThreadPool` and inter-world `PhysicsWorldBatch` worker pool), a versioned binary simulation snapshot format (`APSN` v1), a cross-platform determinism digest/golden contract, and additive C ABI `v1.44`.** Recorded in [ADR 0395](../adr/0395-physics3d-p5-multithreading-snapshots-determinism-and-batch-worlds.md) (must reach `Accepted` during joint Human Review before implementation begins). Preserves `Atlantis::Physics` Core-only isolation, `v1.34`–`v1.43` binary compatibility, zero GPU dependency, and zero new third-party libraries.

## Alternatives Considered

- **Sharing one global `JobSystemThreadPool` across all `PhysicsWorld`s:** Rejected because multiple independent worlds stepped concurrently would share Jolt job/barrier slots and create hidden cross-world contention; keeping `PhysicsWorld` self-contained and forcing `PhysicsWorldBatch` worlds to `JobSystemSingleThreaded` eliminates oversubscription and preserves strict world isolation.
- **Saving only `PhysicsSystem::SaveState` without `CharacterVirtual` or `ContactTriggerReconciler`:** Rejected because Jolt explicitly excludes `CharacterVirtual` from `PhysicsSystem::SaveState`, and omitting reconciler/joint-break state produces spurious `ContactEnter`/`TriggerEnter` events and broken pair suppression after rollback.
- **Duplicating body/vehicle/character command APIs on `AtlantisPhysicsBatch`:** Rejected in favor of `atlantis_physics_batch_get_world(batch, index)` returning non-owning `AtlantisPhysicsWorld*` handles (guarded against premature `world_destroy`), keeping C ABI `v1.44` minimal (11 exports) while giving every batch world full P0–P4B feature parity.

## Testing & Verification Plan

- **T12a — Native Multithreading, Snapshot Rollback & Batch AI (`tests/physics/physics_p5_tests.cpp`):**
  - 0T vs 4T bit-exact parity across rigid bodies, contacts/triggers, characters, joints, ragdolls, and vehicles, plus 1,000-box active collapse wall-clock timing report.
  - `APSN` v1 snapshot save/restore at mid-simulation (including before/after breakable joint fracture, character moving-platform jump, trigger occupancy, ragdoll impulse, and active vehicle drive), verifying bit-exact post-restore state digests & events, plus atomic refusal of truncated, corrupted, and topology-mismatched blobs.
  - `PhysicsWorldBatch` (`16`–`32` worlds, 300 ticks, selective `activeMask`, parallel `restoreSnapshots`), verifying 0T vs 4T bit-exact parity, non-owning destroy guard, and throughput speedup; `module_boundary_tests.cpp` clean.
- **T12b — Additive C ABI `v1.44` (`tests/runtime/capi/`, `tests/tools/project_model/`):**
  - Strict C11 layout/compile checks for the 3 new structs and 45 `atlantis_physics_*` exports; frozen `v1.34`–`v1.43` checks pass; standalone zero-GPU `v1.44` snapshot + 4T + batch test (including refusing `atlantis_physics_world_destroy` on a batch-owned world); `project_model` `1.44.` ABI probe.
- **T12c — Cross-Platform Determinism Golden Gate (`tests/physics/cross_platform_determinism_golden.json`):**
  - 240-tick multi-feature canonical scenario verified bit-for-bit against the committed golden digest on Windows x64 MSVC (Debug & Release, 0T & 4T) AND Linux x64 GCC 13 (Release, 0T & 4T, WSL2 + GitHub Linux CI).
- **T12d — Managed `Atlantis.Engine` & Headless AI Batch Rollout (`tests/csharp/Atlantis.Engine.Tests/Physics3DP5Tests.cs`):**
  - `WorkerThreadCount = 4` vs `0` parity on `Physics3DHost`, `SaveSnapshot`/`RestoreSnapshot` rewind & counterfactual branching parity, `Physics3DBatchRunner` 32-world parallel rollout + instant snapshot episode reset (`0 B/tick` steady-state managed allocation, 0T vs 4T bit-exact parity), and cross-platform digest validation.
- **T9 & Multi-Platform:** All P0–P4B (`-L physics3d`), `editor_app`, `csharp: rules`, untouched legacy samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing`, `Tidefront`), Windows relocated SDK (`v1.44.0`), Linux x64 WSL2 + CI (`lavapipe` + Fatal VVL), Android `arm64-v8a` compile & 45 `atlantis_physics_*` exports, performance gate check, and docs hygiene.

## Risks & Open Questions

- **Empirical MSVC vs GCC 13 lockstep edge cases:** Although `CROSS_PLATFORM_DETERMINISTIC=ON` and locked SSE4.2 (no FMADD/AVX2) are active in `cmake/AtlantisJolt.cmake`, `std::sin`/`cos`/`atan2` or `VehicleConstraint`/`CharacterVirtual` helper math outside Jolt's internal trig could exhibit 1-ULP compiler libm drift. Mitigation: keep all Atlantis-side math in deterministic `float` helpers and empirically verify on both Windows MSVC and Linux GCC 13 during M4; if any specific Jolt subsystem exhibits compiler-libm drift, isolate and document the exact root cause rather than weakening checks.
- **C ABI minor coordination:** PR #798 (`Spec 0360`) is in flight and targets `v1.43` before rebasing onto `main` (`v1.43` already merged in PR #797). At P5 implementation time, claim `v1.44` (or next free additive minor `1.N` if `v1.44` is claimed first).
- **Thread count oversubscription in CI containers:** Low-core CI VMs (2–4 vCPUs) may show modest wall-clock speedup for 4 threads; tests assert strict **correctness and bit-exact determinism** (never flaky wall-clock speedup ratios) while logging measured timings as diagnostic evidence.

## Out of Scope / Future Work

- Networked client-side prediction/rollback transport (`atlantis.remote/1` snapshot streaming) and delta-compressed snapshots.
- Cross-architecture ARM64 NEON physical-device lockstep CI (once Android device CI is introduced).
- Structural world serialization (creating/destroying arbitrary topologies from a standalone binary blob independent of scene authoring).
