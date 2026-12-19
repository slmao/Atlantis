# Spec 0227: Batched Native Boundary, Direct ECS Bulk Transforms & Streaming Sidecar Parser (M5-1)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0227](../plans/0227-m5-batched-native-boundary-and-streaming-sidecar.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0101](../adr/0101-runtime-ecs-core-storage-identity-and-placement.md), [ADR 0103](../adr/0103-runtime-world-operation-boundary.md), [ADR 0248](../adr/0248-batched-capi-replay-contract-and-dotnet11-mobile-amendment.md), [ADR 0259](../adr/0259-scene-component-sidecar-and-prepare-commit-binding.md), [ADR 0260](../adr/0260-runtime-entity-lifecycle-active-state-and-deferred-commands.md), [ADR 0262](../adr/0262-builtin-scene-physics-components-and-transform-sync.md), [ADR 0268](../adr/0268-owner-bulk-world-fast-path-and-streaming-sidecar-decoding.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Eliminate the top four measured native-boundary and scene-load bottlenecks exposed by M4-6 (`gameplay_benchmark.json`) and M4-7 (`TimedRacing`) with zero breaking changes to existing gameplay code, remote protocol (`atlantis.remote/1`), or World schema:
1. **Direct Owner-Side Bulk Transforms & O(1) GUID Index (`R1`):** Replace `atlantis_rt_set_entity_transforms`'s `7×N` `SetProperty` transaction and `atlantis_rt_get_entity_transforms`'s `4×N` property reads with owner-side `RuntimeWorldAccess::getTransformsDirect` / `setTransformsDirect` over an `O(1)` hash index (keeping `runtime_world_access.h` free of `ecs::EntityId` and keeping all-or-nothing validation), reducing `live_batch_transform_10k` from **`166.1 ms/f`** to **`< 5 ms/f`**.
2. **Batched Native Entity Lifecycle & O(N) Batch Spawn/Destroy (`R2`):** Add additive C ABI v1.6 `atlantis_rt_execute_lifecycle_batch` executing FIFO `Spawn`/`Destroy`/`SetActive`/`CheckExists` streams in one P/Invoke crossing, backed by O(N) `RuntimeApplication::spawnEntitiesBatch` (using existing `ecs::createEntities` + `RuntimeWorldAccess::registerOwnerEntities`, removing the O(N²) full-ECS `beforeIds` scan) and `destroyEntitiesBatch`, reducing `live_spawn_destroy_1k` from **`1,923 ms/f`** (`102,102` crossings) to **`< 10 ms/f`** (`1` crossing/flush).
3. **Batched Entity State + Transform Query for `PhysicsWorld.SyncFromScene` (`R3`):** Add additive C ABI v1.6 `atlantis_rt_get_entity_states` and `IWorldView.GetEntityStates`, reducing `PhysicsWorld.SyncFromScene` from `2×(N+M)+2` P/Invoke crossings/tick to at most `2` (`TimedRacing` crossings drop >10× from `13,157` over 473 ticks).
4. **Single-Pass Streaming `Utf8JsonReader` Sidecar Parser (`R4`):** Replace `SceneComponents`'s `StrictJsonValue` DOM tree with a single-pass streaming UTF-8 reader and direct streaming `PrepareFromUtf8` binding path (lazy JSON Pointer formatting on errors only, zero per-number `string` allocations, preserving identical `GSC001`–`GSC007` diagnostics and canonical output), reducing `scene_components_10k` from **`186.6 ms / 114.6 MB`** to **`< 35 ms / < 25 MB`**.

## Problem & Goals

- M4-6 proved pure managed logic is fast and allocation-free (`100K` batch transforms `1.62 ms`, `10K` projectiles `0.32 ms`), while native-boundary crossings and sidecar DOM parsing dominate scale workloads:
  - `live_spawn_destroy_1k`: `1,923 ms/f` (`23,078 ms` / 12 frames; O(N²) `beforeIds` ECS scans + per-entity C ABI calls + per-entity `applyPending()`).
  - `live_batch_transform_10k` / `live_projectiles_10k`: `166 ms/f` (`70,000` `SetProperty` commands + shadow-state pre-validation + `70,000` events per frame).
  - `TimedRacing` (11 physics entities): `13,157` boundary crossings over 473 ticks from per-entity `Exists`/`IsActive` inside `PhysicsWorld.SyncFromScene`.
  - `scene_components_10k`: `186.6 ms` (`parseMs=176.5 ms`), `114.6 MB` managed allocations, 13 GCs from `StrictJsonValue` DOM + eager JSON Pointer string construction.
- **Goals:** Deliver 10×–300× measured speedups on all four measured hotspots while preserving 100% existing semantics, module boundaries (`module_boundary_tests.cpp`), and zero-NuGet/AOT-safe constraints.

## Non-Goals

- No direct native ECS Chunk `Span<T>` exposure to C#, multi-threaded C# Jobs, or binary sidecar format (deferred until post-M5-1 measurements justify them).
- No changes to `atlantis.remote/1`, `worldSchema()`, `RuntimeConnection` semantics, shaders, or render passes.

## Requirements

- **R1 — O(1) `RuntimeWorldAccess` Index & Direct Bulk Transforms:**
  - Switch `RuntimeWorldAccess::Impl::index` from `std::map` to an O(1) hash map (preserving sorted output in `listEntities()`).
  - Add value-only owner methods `getTransformsDirect` and `setTransformsDirect` on `RuntimeWorldAccess` (zero `ecs::EntityId` in `runtime_world_access.h`, atomic up-front validation of non-nil GUIDs, liveness, finiteness, and `Transform`/`WorldMatrix` presence, direct ECS writes with ADR-0050 column-major `Ry*Rx*Rz*S`).
  - Route `atlantis_rt_get_entity_transform(s)` and `atlantis_rt_set_entity_transform(s)` through `RuntimeApplication` -> `RuntimeWorldAccess` direct bulk methods (flushing any pending remote commands first if `hasPending()`).
- **R2 — C ABI v1.6 Batched FIFO Entity Lifecycle & O(N) Spawn/Destroy:**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` `5u -> 6u` (`ExpectedAbiMinor = 6u`, backward-compatible with v1.0–v1.5).
  - Add `AtlantisLifecycleCommand` (`SPAWN`, `DESTROY`, `SET_ACTIVE`, `CHECK_EXISTS`) and `atlantis_rt_execute_lifecycle_batch(rt, commands, out_applied, count)` preserving exact Spec 0219 FIFO semantics (including arbitrary interleaving with `SetComponent`/`RemoveComponent`, active-camera protection, monotonic generations, and skinned-entity teardown).
  - Add owner-only `RuntimeWorldAccess::registerOwnerEntities(const ecs::EntityGuidMap&)` (forward-declared, zero `ecs::EntityId` in `runtime_world_access.h`) and `unregisterOwnerEntities(span<const EntityGuid>)` so `RuntimeApplication::spawnEntitiesBatch` uses `ecs::createEntities` in O(N) with zero `beforeIds` ECS scans and `destroyEntitiesBatch` tears down in O(N).
  - Update `EntityCommandBuffer.Flush` on live hosts to pack all native commands + `CheckExists` probes into one scratch buffer and flush in **1 P/Invoke crossing**.
- **R3 — C ABI v1.6 Batched Entity States & `PhysicsWorld.SyncFromScene`:**
  - Add `atlantis_rt_get_entity_states(rt, guids, out_flags, out_transforms, count)` returning packed `EXISTS (1) | ACTIVE (2)` bit flags plus optional direct ECS transforms in one O(N) call.
  - Add additive default method `IWorldView.GetEntityStates(ReadOnlySpan<EntityGuid>, Span<byte>, Span<TransformData>)`, implemented by `LiveWorldView` (1 P/Invoke via reusable scratch buffers) and `HeadlessWorldView`.
  - Update `PhysicsWorld.SyncFromScene` to sync colliders and triggers via `GetEntityStates` (eliminating per-entity `Exists`/`IsActive` crossings while keeping steady-state allocations at `0 B`).
- **R4 — Single-Pass Streaming `Utf8JsonReader` Sidecar Parser & Direct Binding:**
  - Replace `StrictJsonValue` DOM construction in `SceneComponents.cs` with a single-pass streaming `Utf8JsonReader` parser (`CommentHandling=Disallow`, `AllowTrailingCommas=false`, `MaxDepth=32`, duplicate-key checks at all scopes, direct `Utf8Parser` numeric decoding, lazy JSON Pointer construction on diagnostics only).
  - Add direct streaming `PrepareFromUtf8` used by `PrepareFromManifest` to bind directly into `ComponentStore` via reusable field scratch storage without allocating intermediate `SceneComponentsDocument` trees, while keeping `ParseAndValidate` and canonical `WriteCanonicalJson` behavior bit-identical for `Atlantis.ComponentsCli` and Editor.

## Design

```mermaid
flowchart LR
    CS["C# GameLogic / PhysicsWorld / EntityCommandBuffer"] -->|"1 P/Invoke: set/get_transforms, get_entity_states, execute_lifecycle_batch"| CAPI["atlantis_runtime_capi v1.6"]
    CAPI -->|"Owner Fast Path"| APP["RuntimeApplication (entityLifecycle_ + ecs::createEntities)"]
    APP -->|"O(1) Hash Index + Direct ECS R/W"| RWA["RuntimeWorldAccess (GUID/Value-Only Header)"]
    RWA --> ECS["BakedScene ecs::World (16 KiB Chunks)"]
    JSON[".components.json UTF-8"] -->|"Single-Pass Utf8JsonReader (Zero DOM)"| PREP["PreparedSceneComponents -> ComponentStore"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0268](../adr/0268-owner-bulk-world-fast-path-and-streaming-sidecar-decoding.md) (authorizing owner-only direct ECS bulk transform/lifecycle registration on `RuntimeWorldAccess` without leaking `ecs::EntityId` or breaking ADR-0103 client event rules, additive C ABI v1.6 batch endpoints, and single-pass streaming sidecar decoding).

## Alternatives Considered

- **Keep routing `atlantis_rt_set_entity_transforms` through `submitTransaction` and optimize `SetProperty`:** Rejected — `SetProperty` transactions must project shadow state, validate schemas per field, and emit `7×N` events for remote clients; local Gameplay Host bulk transforms do not need `7×N` property events (ADR-0103 explicitly distinguishes owner direct ECS edits from remote boundary commands).
- **Introduce a binary `.components.bin` cooked format in M5-1:** Rejected — streaming `Utf8JsonReader` already eliminates >80% of DOM/GC overhead without introducing a second format or breaking human-inspectable sidecars; revisit binary sidecars only if streaming UTF-8 remains a bottleneck above 10K components.

## Verification Plan

1. **C++ World, Runtime & CAPI Tests:** `world` tests (including `module_boundary_tests` proving `EntityGuid` stays strictly in its 3 allowed headers and zero `ecs::EntityId` leaks into `runtime_world_access.h`), `runtime_capi` tests (new v1.6 batch lifecycle FIFO interleaving, generation refusal, active-camera refusal, `get_entity_states`, direct bulk transforms).
2. **C# Full Suite (`ctest -L csharp`):** All 50+ C# suites pass 100% (`VVL_HITS=0`), including strict `scene-components` (`GSC001`–`GSC007` exact diagnostic parity), `entity-lifecycle` (FIFO spawn/set/destroy/respawn interleaving), `scene-physics-headless` (`0 B` steady-state alloc), `ruins-adventure`, and `timed-racing`.
3. **M5-1 Scale & Regression Benchmarks:** Re-run Release `gameplay-bench --mode all` and compare against M4-6 baseline (`live_spawn_destroy_1k < 10 ms/f`, `live_batch_transform_10k < 5 ms/f`, `scene_components_10k < 35 ms / < 25 MB`, `TimedRacing` boundary crossings reduced >10×), plus run `atlantis_runtime --gate` (`--gate --applies` is `true` for `src/world/` & `src/runtime/`) and verify Release `atlantis_windows_sdk_dist` builds cleanly.
