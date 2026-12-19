# ADR 0268: Owner-Side Bulk World Fast Path, C ABI v1.6 Batching, and Streaming Sidecar Decoding

- **Status:** Proposed
- **Date:** 2026-12-19
- **Spec / Plan:** [Spec 0227](../specs/0227-m5-batched-native-boundary-and-streaming-sidecar.md), [Plan 0227](../plans/0227-m5-batched-native-boundary-and-streaming-sidecar.md)
- **Supersedes / Amends:** Extends [ADR 0103](0103-runtime-world-operation-boundary.md) (owner-only bulk helpers), [ADR 0248](0248-batched-capi-replay-contract-and-dotnet11-mobile-amendment.md) (C ABI v1.6), and [ADR 0259](0259-scene-component-sidecar-and-prepare-commit-binding.md) (streaming parser)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

M4-6 (`gameplay_benchmark.json`) and M4-7 (`TimedRacing`) measured four high-impact CPU/allocation bottlenecks across the native C ABI boundary and managed sidecar loading:
1. `live_spawn_destroy_1k` (`1,923 ms/f`, `102,102` crossings): O(N²) full-ECS `beforeIds` scans inside `RuntimeApplication::spawnEntity` plus per-entity P/Invoke calls in `EntityCommandBuffer.Flush`.
2. `live_batch_transform_10k` (`166.1 ms/f`): `atlantis_rt_set_entity_transforms` lowered N transforms into `7×N` `SetProperty` commands submitted through `RuntimeConnection::submitTransaction` (shadow-state pre-validation + `7×N` events).
3. `PhysicsWorld.SyncFromScene` (`13,157` crossings over 473 ticks in `TimedRacing`): per-entity `Exists`/`IsActive` P/Invokes on every fixed tick.
4. `scene_components_10k` (`186.6 ms`, `114.6 MB`, 13 GCs): `StrictJsonValue` DOM construction and eager JSON Pointer string allocation on valid files.

## Decision

1. **Owner-Only Direct Bulk World Operations on `RuntimeWorldAccess` (Zero `ecs::EntityId` Leak):** Extend `RuntimeWorldAccess` with owner-only `getTransformsDirect`, `setTransformsDirect`, `registerOwnerEntities(const ecs::EntityGuidMap&)`, and `unregisterOwnerEntities`, backed by an `O(1)` hash index (keeping `listEntities()` sorted). `runtime_world_access.h` continues to name zero `ecs::EntityId`, archetype, or component C++ types, and `EntityGuid` remains restricted to its three existing World headers. Direct owner bulk transforms validate all inputs up front (all-or-nothing atomicity) and bypass `RuntimeConnection::submitTransaction` and `PropertyChanged` events per ADR-0103's owner-direct-access rule; remote `RuntimeConnection` commands and events remain completely unchanged.
2. **Additive C ABI v1.6 Batch Endpoints (`atlantis_runtime_capi`):** Bump `ATLANTIS_CAPI_VERSION_MINOR` to `6u` and add:
   - `atlantis_rt_execute_lifecycle_batch` executing FIFO `SPAWN`/`DESTROY`/`SET_ACTIVE`/`CHECK_EXISTS` commands in one P/Invoke crossing, allowing `EntityCommandBuffer.Flush` to preserve exact Spec 0219 interleaving semantics in `O(1)` crossings and `O(N)` native time via `ecs::createEntities`.
   - `atlantis_rt_get_entity_states` returning packed `EXISTS|ACTIVE` flags and optional direct transforms in one P/Invoke crossing, consumed by `IWorldView.GetEntityStates` and `PhysicsWorld.SyncFromScene`.
3. **Single-Pass Streaming `Utf8JsonReader` for `atlantis.scene_components/1`:** Replace `StrictJsonValue` DOM allocation with a single-pass streaming `Utf8JsonReader` validator/decoder and a direct streaming `PrepareFromUtf8` runtime binding path. Keep `atlantis.scene_components/1` text format, `GSC001`–`GSC007` diagnostics, and canonical output byte-identical; defer any binary sidecar format unless streaming UTF-8 remains a measured bottleneck.

## Consequences

- **Positive:** Projected >50× speedup on 10K live transforms, >150× speedup on 1K live spawn/destroy, >10×–1000× fewer `PhysicsWorld` boundary crossings, and >5× faster/leaner 10K sidecar loads with zero user code changes and zero new dependencies.
- **Trade-offs:** Direct local C ABI transform writes do not emit `RuntimeConnection` `PropertyChanged` events (explicitly consistent with ADR-0103; `getProperty` and rendering always observe the updated `Transform` and `WorldMatrix` immediately). C ABI minor version moves `1.5 -> 1.6` (additive only; old v1.5 callers remain binary-compatible).

## Alternatives Considered

- **Expose `ecs::EntityId` or direct ECS Chunk `Span<T>` across C ABI:** Rejected — breaks ADR-0103's GUID-only boundary and creates lifetime/safety hazards before M5-2's scheduling contract exists.
- **Optimize inside `submitTransaction` for `SetProperty`:** Rejected — cannot eliminate shadow-state projection or `7×N` event allocation without breaking remote transaction semantics (ADR-0104).
- **Add binary `.components.bin` cooked sidecar format:** Rejected for M5-1 — single-pass streaming UTF-8 solves the measured DOM allocation problem without introducing a second persistence format.
