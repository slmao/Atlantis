# ADR 0395: Physics3D P5 Multithreading, `APSN` v1 Snapshots, Cross-Platform Digest & Batched AI Worlds

- **Status:** Accepted
- **Date:** 2026-12-31
- **Deciders:** slmao
- **Acceptance:** Joint Spec 0361 + ADR 0395 + Plan 0361 human sign-off ([PR #801](https://github.com/slmao/Atlantis/pull/801); additive C ABI landed at `v1.45` after [PR #798](https://github.com/slmao/Atlantis/pull/798) claimed `v1.44`)
- **Related Spec:** [Spec 0361](../specs/0361-physics3d-p5-threading-snapshots-and-batch-ai.md)
- **Related Plan:** [Plan 0361](../plans/0361-physics3d-p5-threading-snapshots-and-batch-ai.md)
- **Builds On:** [ADR 0378](0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md), [ADR 0382](0382-physics3d-p1-filtering-queries-and-deterministic-events.md), [ADR 0384](0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md), [ADR 0388](0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md), [ADR 0390](0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md), [ADR 0393](0393-physics3d-p4b-ragdoll-hierarchy-wheeled-vehicle-and-step-hooks.md)

Record one directional decision set and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

P0–P4B established deterministic single-threaded 3D physics across rigid bodies, shapes, queries, events, characters, joints, ragdolls, and wheeled vehicles. Adding P5 (multithreading, state snapshots, cross-platform determinism verification, and batched AI worlds) introduces five concrete architectural constraints verified against Jolt `v5.7.0` (`Docs/Architecture.md` & headers):

1. **Multithreaded callback arrival order:** Under `JPH::JobSystemThreadPool`, Jolt executes `ContactListener` callbacks concurrently from multiple worker threads; callback order and `GetActiveBodies()` order are non-deterministic even with `CROSS_PLATFORM_DETERMINISTIC=ON`.
2. **Incomplete Jolt `PhysicsSystem::SaveState`:** Jolt's `PhysicsSystem::SaveState(EStateRecorderState::All)` saves bodies, contacts, joints, ragdolls, and `VehicleConstraint`s, but explicitly does **not** save `JPH::CharacterVirtual` instances or Atlantis wrapper state (`ContactTriggerReconciler` active contact/trigger tables, per-joint fracture & `disabledBodyPairs_`, ragdoll modes, tick guards). Furthermore, `PhysicsSystem::RestoreState` requires an identical live topology (`BodyID`s and constraint order).
3. **Cross-platform hash canonicalization:** Raw C/C++ struct memory contains padding and signed `-0.0f` values that differ across compilers/ABIs; cross-platform lockstep requires a canonical padding-free digest and explicit build provenance.
4. **Intra-world vs inter-world parallelism:** Running `JPH::JobSystemThreadPool` inside each of `N` parallel AI worlds causes severe `N × W` thread oversubscription and cache thrashing, whereas each independent `PhysicsSystem` shares zero mutable state and scales cleanly under inter-world parallelism.
5. **Minimal C ABI surface & safe ownership:** Exposing a separate parallel set of body/query/character/joint/ragdoll/vehicle C ABI functions for batch worlds would double the C ABI surface, while exposing raw `AtlantisPhysicsWorld*` pointers without ownership tracking risks double-free if a caller passes a batch-owned world to `atlantis_physics_world_destroy`.

## Decision

1. **D1 — Opt-In `JPH::JobSystemThreadPool` & Canonical Contact-Order Sorting:**
   - Default `PhysicsWorldConfig::workerThreadCount = 0u` retains `JPH::JobSystemSingleThreaded` (zero thread-spawn cost for existing workloads). Opt-in `1..16` (or `kAutoWorkerThreads = 0xFFFFFFFFu` clamped to `1..16`) instantiates a per-world `JPH::JobSystemThreadPool` behind `std::unique_ptr<JPH::JobSystem>`.
   - `ContactTriggerReconciler::reconcileStep` canonically sorts `addedAndPersisted` raw snapshots before sub-shape deduplication (with deterministic tie-breaking on equal `penetrationDepth`), guaranteeing bit-exact parity between `workerThreadCount == 0` and `workerThreadCount > 0`.
   - `Atlantis::Physics` privately links `Threads::Threads` on POSIX targets while keeping all public headers OS- and Jolt-free.

2. **D2 — Versioned `APSN` v1 Binary Snapshot Envelope & Atomic Topology-Guarded Restore:**
   - Define a 64-byte little-endian `APSN` v1 header carrying `magic`, `formatVersion = 1`, `topologyHash` (64-bit FNV-1a over live body/shape/character/joint/ragdoll/vehicle handles, generations, and Jolt `BodyID`s), tick counters, `stateDigest`, section byte lengths, and 64-bit FNV-1a `payloadChecksum`.
   - Serialize three ordered payload sections: (1) `PhysicsSystem::SaveState(..., EStateRecorderState::All)`, (2) slot-ordered `CharacterVirtual::SaveState(...)`, and (3) Atlantis wrapper & `ContactTriggerReconciler` state (including joint `broken` + `activeDisabledPair` to restore `contactListener.disabledBodyPairs_` accurately when rewinding before fracture).
   - `restoreSnapshot()` atomically validates header, bounds, checksum, and `topologyHash` before mutating any state, clears pending queues & `lastEvents`, refreshes cached readbacks, and rejects mismatches with `InvalidArgument` without corrupting the live world.

3. **D3 — Padding-Free 64-Bit State Digest, Provenance Descriptor & Committed Cross-Platform Golden:**
   - Implement `computeStateDigest()` using little-endian 64-bit FNV-1a over canonically sorted live bodies, characters, joints, ragdolls, vehicles, and `lastEvents`, normalizing IEEE-754 `-0.0f` to `+0.0f`.
   - Expose `PhysicsDeterminismInfo` (Jolt version/commit SHA, `CROSS_PLATFORM_DETERMINISTIC`, precision, worker count, compiler/arch/config).
   - Gate cross-platform lockstep with a committed 240-tick multi-feature golden (`tests/physics/cross_platform_determinism_golden.json`) verified on Windows x64 MSVC (Debug & Release, 0T/4T) and Linux x64 GCC 13 (Release, 0T/4T, local WSL2 + CI).

4. **D4 — Inter-World Parallel `PhysicsWorldBatch` with Synchronous Owner-Thread Join:**
   - Add `PhysicsWorldBatch` owning `1..256` independent `PhysicsWorld` instances (internally locked to `workerThreadCount = 0` / `JobSystemSingleThreaded`) and a persistent `0..16`-thread C++20 worker pool synchronized via `std::mutex` + `std::condition_variable` + generation counter.
   - Maintain strict owner-thread safety: callers interact with the batch and its worlds exclusively on the batch owner thread; during `stepBatch` and `restoreSnapshots`, the owner thread blocks until all workers finish invoking internal friend hooks (`PhysicsWorld::stepFromBatchWorker` / `restoreSnapshotFromBatchWorker`), guaranteeing zero data races and bit-exact `batchWorkerThreads == 0` vs `> 0` parity.

5. **D5 — Additive Standalone C ABI `v1.44` (11 Exports) with Borrowed Non-Owning Batch World Handles:**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `44u` (or next free minor `1.N`; `v1.34`–`v1.43` frozen) adding `AtlantisPhysicsBatch`, 3 zero-implicit-padding C11 structs, and 11 zero-GPU exports (`world_create_v2`, `get_determinism_info`, `world_compute_digest`, `snapshot_{save,restore}`, `batch_{create,destroy,get_world,step,compute_digests,restore_snapshots}`; 45 `atlantis_physics_*` exports total).
   - `atlantis_physics_batch_get_world(batch, index)` returns a borrowed `AtlantisPhysicsWorld*` marked `ownedByBatch = true` so all P0–P4B world APIs work seamlessly on batch worlds while `atlantis_physics_world_destroy` safely refuses batch-owned wrappers without freeing them.
   - Expose matching managed APIs on `IPhysics3DView` / `Physics3DHost` and `Physics3DBatchRunner` in `Atlantis.Engine` (`0 B/tick` steady-state allocation; zero Editor/GPU/NuGet changes).

## Consequences

### Positive

- Large single-world scenes unlock multi-core scaling opt-in (`JobSystemThreadPool`) while preserving 0T vs 4T bit-exact determinism and zero overhead for single-threaded games.
- Instant deterministic rollback, counterfactual replay branching, and parallel RL/AI episode resets work uniformly across bodies, characters, joints, ragdolls, vehicles, and contact/trigger events.
- Cross-platform determinism is promoted from assumption to CI-enforced Windows MSVC + Linux GCC 13 empirical verification.
- Inter-world `PhysicsWorldBatch` scales headless AI physics linearly across CPU cores without thread oversubscription or duplicating P0–P4B C ABI functions.

### Negative / Trade-offs

- `APSN` v1 snapshots require matching live topology (`topologyHash`) and do not serialize structural entity creation/destruction deltas; callers needing dynamic spawn rollback must pair snapshots with structural lifecycle reset or recreate the world.
- Per-world `JobSystemThreadPool` allocates worker threads per opt-in multithreaded world; callers creating many concurrent worlds should use `PhysicsWorldBatch` (`D4`) instead of spawning many multithreaded standalone worlds.
- Cross-architecture ARM64 NEON runtime lockstep remains unverified until Android hardware CI exists (compilation and 45-symbol ABI export are verified now).

## Alternatives Considered

- **Global singleton `JobSystemThreadPool` shared by all `PhysicsWorld`s:** Rejected to preserve strict world isolation and avoid cross-world barrier interference.
- **Separate batch-specific C ABI command/query structs instead of borrowed `AtlantisPhysicsWorld*`:** Rejected due to massive ABI duplication (would duplicate 30+ P0–P4B structs/functions with zero functional gain).
- **JSON text snapshots instead of binary `APSN` v1:** Rejected because Jolt's `StateRecorderImpl` is binary and encodes internal warm-start contact/constraint impulses required for bit-exact post-restore simulation.
