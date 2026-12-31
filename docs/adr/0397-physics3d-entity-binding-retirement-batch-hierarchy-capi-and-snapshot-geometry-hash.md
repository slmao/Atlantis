# ADR 0397: Physics3D ECS Binding Retirement, Batched Entity Hierarchy C ABI `v1.46` & `APSN` v2 Geometry Fingerprinting

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** slmao
- **Acceptance:** Approved jointly with Spec 0364 & Plan 0364 ([PR #809](https://github.com/slmao/Atlantis/pull/809), 2027-01-01)
- **Related Spec:** [Spec 0364](../specs/0364-physics3d-entity-lifecycle-batch-hierarchy-and-snapshot-geometry.md)
- **Related Plan:** [Plan 0364](../plans/0364-physics3d-entity-lifecycle-batch-hierarchy-and-snapshot-geometry.md)
- **Amends / Builds On:** Amends [ADR 0395](0395-physics3d-p5-multithreading-snapshots-determinism-and-batch-worlds.md) D2 (`APSN` `formatVersion` `1 -> 2` and immutable geometry hashing); builds on [ADR 0378](0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md) and [ADR 0384](0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md)

Record one directional decision set and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

Post-P5 external code review against `5b32ec3` surfaced three tightly coupled architectural/contract gaps (after pure bugfix items `01`, `02`, `04`, `06`, `08` landed in [PR #807](https://github.com/slmao/Atlantis/pull/807)):

1. **Per-entity hierarchy queries (`07`):** `Physics3DHost.StepAndSync` queries `world.TryGetParent(guid, out _)` per moving object, triggering `O(N)` `atlantis_rt_get_entity_parent` P/Invokes in Live mode even when all entities are roots.
2. **Stale ECS entity writeback & ghost colliders (`05 / 05b`):** `EntityCommandBuffer.Flush` destroys ECS entities at the end of a fixed tick without retiring `Physics3DHost` bodies/characters; on the next tick, writeback uses only `EntityGuid`, causing `HeadlessWorldView.SetTransform` to resurrect deleted entities or overwrite respawned same-GUID entities, while the old Jolt collider remains active. Simultaneously, standalone headless tests routinely attach synthetic `EntityRef` tags to bodies on an empty `HeadlessWorldView`, so blindly destroying bodies absent from `IWorldView` would break standalone simulations.
3. **Geometry-blind snapshot topology hash (`03`):** `APSN` v1 `computeTopologyHash()` omits immutable shape dimensions, local center, scale, cooked shape content, and constraint/vehicle bindings, allowing snapshots to restore across mismatched collision geometries silently.

## Decision

1. **D1 — Additive C ABI `v1.46` Batched Entity Binding/Hierarchy Export & `IWorldView` Contract:**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `46u` (or next free minor `1.N`; `v1.34`–`v1.45` frozen) adding zero-implicit-padding `AtlantisEntityBindingStateV1` (`104 B`: `struct_size`, `flags`, `generation`, `parent_guid`, `parent_world_col_major[16]`, `reserved[2]`) and `atlantis_rt_get_entity_binding_states(rt, guids, out_states, count)`.
   - `RuntimeApplication::getEntityBindingStatesBatch` resolves existence, active flag, generation, live parent GUID, and parent world matrix (calling `scene_->world.updateTransforms()` at most once if any queried entity has a live parent, skipping matrix evaluation for roots).
   - Expose pure-managed `EntityBindingState` and default-implemented `IWorldView.SupportsBatchEntityBindings` + `IWorldView.GetEntityBindingStates`. `LiveWorldView` routes to `atlantis_rt_get_entity_binding_states` (`O(1)` P/Invoke crossings/tick, `0 B/tick` steady-state); `HeadlessWorldView` queries its entity dictionary directly (`0` `TryGetParent` calls); custom `IWorldView` implementations fall back safely to per-entity `Exists`/`GetGeneration`/`TryGetParent` so dynamic reparenting never goes stale.

2. **D2 — Three-State ECS Binding Lifecycle (`Unbound` / `PendingObserve` / `BoundLive`) & Pre-Tick Retirement:**
   - Keep `HeadlessWorldView.SetTransform` creation semantics untouched globally.
   - Classify every `Physics3DHost` body and character binding as:
     - `Unbound`: nil `EntityGuid`, `Generation == 0`, or batch/no-world usage (never auto-retired).
     - `PendingObserve`: non-nil `EntityRef` not yet observed alive in `IWorldView` (preserves standalone unseeded tests and allows same-tick `Commands.Spawn` + `CreateBody` promotion after flush).
     - `BoundLive`: observed alive in `IWorldView` with exact `(EntityGuid, Generation)` (set immediately at creation/`SyncFromScene` when alive, or promoted on first `BeginTick` observation).
   - In `Physics3DHost.BeginTick`, issue one batched `world.GetEntityBindingStates` across all occupied `BoundLive`/`PendingObserve` bodies (including sleeping bodies) and characters: promote live `PendingObserve` entries, immediately retire & flush any `BoundLive` entry whose `(Guid, Generation)` is gone or superseded (removing its collider before pre-step queries and allowing Jolt/reconciler to emit old-generation `Exit` exactly once on the step), and reuse the fetched states for root writeback (`O(1)` total crossings). Re-query in one batch only for parented targets after root transforms update, and filter all `SetTransforms` writebacks (bodies, characters, ragdoll limbs, visual wheels) strictly to live matching `(Guid, Generation)`.

3. **D3 — `APSN` `formatVersion = 2` with Immutable Geometry & Binding Fingerprints (Amends ADR 0395 D2):**
   - Bump `kApsnFormatVersion` from `1u` to `2u` (unchanged 64-byte header and C ABI surface). Explicitly reject `formatVersion != 2u` with `PhysicsErrorCode::InvalidArgument` stating the version mismatch; no automatic migration from v1 is provided because `APSN` snapshots are transient runtime rollback/AI-reset buffers rather than persisted disk assets.
   - Store creation-time 64-bit FNV-1a immutable content hashes (canonical `-0.0f -> +0.0f`, `worldId`-independent) on `ShapeSlotEntry`, `SlotEntry`, `CharacterSlotEntry`, `JointSlotEntry`, `RagdollSlotEntry`, and `VehicleSlotEntry` (covering shape kind, dimensions, `localCenter`, `scale`, cooked `.aphysshape` payload hash, filter masks, motion quality, mass/material/damping, character capsule dimensions, and constraint/ragdoll/vehicle structural bindings) and fold them into `computeTopologyHash()`. Mutable runtime state (pose, velocity, sleep, contacts, controls, break state, ragdoll mode) remains excluded so compatible multi-world broadcast resets work identically.

## Consequences

### Positive

- Eliminates entity resurrection, same-GUID respawn overwrite, and ghost colliders for dynamic, sleeping, and character ECS bindings without breaking standalone unseeded physics tests or `HeadlessWorldView.SetTransform`.
- Reduces Live `Physics3DHost` entity/hierarchy boundary crossings from `O(N)` (`1,000+` P/Invokes/tick) to `O(1)` (`1–2` batched calls/tick) with always-fresh reparent/parent-move/parent-delete handling.
- Prevents silent pose transplantation onto mismatched collision geometry during `APSN` snapshot restore with an explicit, unmistakable `formatVersion = 2` contract.

### Negative / Trade-offs

- Any existing serialized `APSN` v1 snapshot blob from PR #805 must be regenerated under `APSN` v2 (acceptable because snapshots are runtime-only transient buffers).
- Custom third-party `IWorldView` implementations that do not override `GetEntityBindingStates` still execute the safe per-entity default fallback until they opt into `GetEntityBindingStates`.
- Adds one `atlantis_rt_get_entity_binding_states` export (`v1.46`) touching `RuntimeApplication` and `runtime_capi.cpp`.

## Alternatives Considered

- **Global `HeadlessWorldView.SetTransform` no-op for missing entities:** Rejected; leaves ghost colliders in Jolt and fails to protect same-GUID respawned entities (`Gen 2`).
- **Parent-free caching inside `Physics3DHost` without C ABI `v1.46`:** Rejected; cannot detect dynamic reparenting or moving parents safely and still requires a separate batched generation query for `05`.
- **Silent `topologyHash` change under `APSN` `formatVersion = 1`:** Rejected; bumping to `formatVersion = 2` gives explicit version diagnostics instead of confusing topology hash mismatches on old buffers.
