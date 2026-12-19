# Plan 0227: Batched Native Boundary, Direct ECS Bulk Transforms & Streaming Sidecar Parser (M5-1)

- **Spec:** [Spec 0227](../specs/0227-m5-batched-native-boundary-and-streaming-sidecar.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement **Spec 0227 (M5-1)** eliminating the four measured M4-6/M4-7 bottlenecks (`live_spawn_destroy_1k`, `live_batch_transform_10k`, `PhysicsWorld.SyncFromScene` crossings, and `scene_components_10k` DOM parsing) while keeping all existing module boundaries, remote protocol, and `GSC001`–`GSC007` contracts intact.

## Milestones

1. **M1 — `RuntimeWorldAccess` O(1) Hash Index & Owner Bulk Fast Path (`R1`, `R2`):**
   - Switch `RuntimeWorldAccess::Impl::index` to an O(1) hash map (keeping `listEntities()` sorted).
   - Add `BulkTransformValue`, `getTransformsDirect`, `setTransformsDirect`, `registerOwnerEntities(const ecs::EntityGuidMap&)`, and `unregisterOwnerEntities` in `src/world/` (zero `ecs::EntityId` in `runtime_world_access.h`, zero new World headers naming `EntityGuid`).
   - Add World unit tests covering direct bulk reads/writes, atomic failure rollback, owner register/unregister parity, and `module_boundary_tests`.
2. **M2 — `RuntimeApplication` O(N) Batch Lifecycle & C ABI v1.6 (`R1`, `R2`, `R3`):**
   - Add `getEntityTransformsBatch`, `setEntityTransformsBatch`, `getEntityStatesBatch`, `spawnEntitiesBatch`, `destroyEntitiesBatch`, and `executeLifecycleBatch` on `RuntimeApplication` (using `ecs::createEntities` in O(N), removing `beforeIds` full-ECS scans).
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `6u`; route `get/set_entity_transform(s)` to direct bulk methods; add `atlantis_rt_execute_lifecycle_batch` and `atlantis_rt_get_entity_states`.
   - Extend `tests/runtime/capi/runtime_capi_tests.cpp` for v1.6 batch lifecycle FIFO interleaving, state queries, and direct bulk transforms.
3. **M3 — Managed `Atlantis.Engine` Batching & Streaming Sidecar Parser (`R2`, `R3`, `R4`):**
   - Update `NativeMethods.cs` (`ExpectedAbiMinor = 6u`), `NativeTypes.cs`, `NativeRuntimeBridge.cs`, `Interfaces.cs` (`IWorldView.GetEntityStates`), `EntityLifecycle.cs` (`EntityCommandBuffer.Flush` single-crossing FIFO batch), `GameHost.cs`, and `PhysicsWorld.cs` (`SyncFromScene` via `GetEntityStates`, `0 B` steady-state alloc).
   - Replace `StrictJsonValue` DOM parsing in `SceneComponents.cs` with single-pass streaming `Utf8JsonReader` + direct `PrepareFromUtf8` runtime binding, preserving exact `GSC001`–`GSC007` diagnostics.
4. **M4 — Verification, Benchmarks, Performance Gate & Doc Sync:**
   - Run C++ `world` + `runtime_capi` tests and full Debug `ctest -L csharp` (`VVL_HITS=0`, 100% pass).
   - Run Release `gameplay-bench --mode all` and `TimedRacing` timing check; update report-only `tests/csharp/baselines/<machine>/gameplay_benchmark.json` and `examples/csharp/TimedRacing/baselines/<machine>/timed_racing.timing.json` with before/after measurements.
   - Run Release `atlantis_runtime --gate` (selected by `--gate --applies`) and verify Release `atlantis_windows_sdk_dist` builds cleanly; sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/world/include/atlantis/world/access/runtime_world_access.h`, `src/world/src/access/runtime_world_access.cpp`
- `src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/runtime_application.cpp`
- `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp`
- `src/csharp/Atlantis.Engine/{Interfaces.cs,EntityLifecycle.cs,GameHost.cs,PhysicsWorld.cs,SceneComponents.cs,Native/NativeMethods.cs,Native/NativeTypes.cs,Native/NativeRuntimeBridge.cs}`
- `tests/world/world_access_query_tests.cpp` (or new `world_access_bulk_tests.cpp` in `tests/world/CMakeLists.txt`)
- `tests/runtime/capi/runtime_capi_tests.cpp`
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`
- `tests/csharp/baselines/amd-radeon-rx-7900-xt-windows-60hz/gameplay_benchmark.json` (report-only baseline refresh)
- `examples/csharp/TimedRacing/baselines/amd-radeon-rx-7900-xt-windows-60hz/timed_racing.timing.json` (report-only baseline refresh)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to `shaders/`, `src/renderer/`, `src/rhi/`, `src/remote/`, `src/editor_app/`, `tests/performance/baselines/`, or NuGet/lock files. Zero new dependencies.

## Verification Checklist

- [ ] `ctest` passes 100% for World (incl. `module_boundary_tests`), `runtime_capi`, and `-L csharp` (`VVL_HITS=0`, `csharp: rules`, `0 B` steady-state `PhysicsWorld.SyncFromScene`).
- [ ] Release `gameplay-bench --mode all` meets Spec 0227 targets (`live_spawn_destroy_1k < 10 ms/f`, `live_batch_transform_10k < 5 ms/f`, `scene_components_10k < 35 ms / < 25 MB`, `TimedRacing` crossings reduced >10×).
- [ ] Release `atlantis_runtime --gate` passes (required by `--gate --applies`) and `atlantis_windows_sdk_dist` stages cleanly.

## Rollback & Definition of Done

Revert the implementation PR commit; C ABI v1.6 additions are strictly additive and backward-compatible with v1.5 callers. See [definition-of-done.md](../process/definition-of-done.md).
