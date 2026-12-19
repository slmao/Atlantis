# ADR 0273: Pure-Managed Animation State Machine and Two-Stage Async Asset Loading

- **Status:** Proposed
- **Date:** 2026-12-20
- **Spec / Plan:** [Spec 0232](../specs/0232-m5-animation-state-machine-and-async-assets.md), [Plan 0232](../plans/0232-m5-animation-state-machine-and-async-assets.md)
- **Supersedes / Amends:** Extends [ADR 0252](0252-companion-skin-animation-artifacts-and-host-skinning-path.md) (managed state-machine & event layer over `AnimationHost`), [ADR 0256](0256-runtime-scene-switching-and-versioned-save-store.md) (scene-switch cancellation and preloaded scene reuse), and [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md) (additive C ABI v1.7)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

`AnimationHost` (Spec 0211) already performs skeletal skinning, rigid-node evaluation, and smooth crossfade blending (`blendDurationSeconds`), and `RuntimeApplication` (Specs 0215/0219) already supports runtime scene switching and dynamic entity spawning. However:
1. Gameplay code has no declarative parameter-driven animation state machine or animation timeline event channel, forcing repetitive clip-tracking boilerplate.
2. Dynamic entity spawning and scene switches read and decode uncached `.amesh`/`.amat`/`.atex`/`.ascene` files synchronously on the frame thread, causing frame hitches and leaving no cancellation or ref-counted release contract.

## Decision

1. **Pure-Managed Reflection-Free `AnimationGraph` & `AnimatorHost` Over `IAnimationView` + `EventBus`:** Keep state-machine logic, typed parameter evaluation (`Bool`/`Int`/`Float`/`Trigger`), `AnyState` / `HasExitTime` transition rules, and timeline event emission strictly inside `Atlantis.Engine` as a standard `IGameSystem` (`SystemScheduler.AddAnimators`). `AnimatorHost` syncs entity `Exists|Active` once per tick via `IWorldView.GetEntityStates`, calls `IAnimationView.Play(..., blendDurationSeconds)` only on state entry/transition, and publishes zero-allocation `AnimationEvent` / `AnimationStateChangedEvent` structs onto `IGameContext.Events`.
2. **Two-Stage Lazy Async Asset Loading Inside `Atlantis::RuntimeHost` (C ABI v1.7):** Introduce a private `AsyncAssetLoader` in `src/runtime/` obeying both [ADR 0004](0004-phase1-threading-baseline.md) and [ADR 0043](0043-asset-system-module-boundary.md):
   - **Stage 1 (Background CPU Worker, lazily spawned):** Runs read-only `Atlantis::AssetSystem` disk I/O and decoding for `Mesh` (+ `.askin`/`.aanim`/pick geometry), `Material` (+ referenced `.atex` textures), and `Scene` preloads, polling an atomic cancellation flag between sub-steps and never touching `rhi::Device`, `World`, or `Renderer`. Zero worker threads exist for applications that never request async loads.
   - **Stage 2 (Frame-Thread Budgeted Commit & Ref-Counted Release):** `RuntimeApplication::pumpAsyncAssetLoads(maxCommits)` commits ready CPU payloads into Vulkan/host maps between frames, tracks explicit per-asset pin counts, auto-cancels scene-scoped requests on committed `performSceneSwap`, reuses preloaded scene payloads in `switchToCatalogScene`, safely releases unpinned GPU resources without invalidating live `Renderable` entities, and joins the worker thread in `shutdown()` before `device_->waitIdle()`.
3. **Deterministic Headless Parity (`HeadlessAssetLoader`):** Expose `IAssetLoader` on `IGameContext.Assets` backed by C ABI v1.7 in `GameHost` and by a deterministic fixed-tick `HeadlessAssetLoader` in `ReplayRunner` so replay tests verify load/cancel/scene-switch/release sequencing with zero thread-timing nondeterminism.

## Consequences

- **Positive:** Eliminates frame-thread disk/decode hitches for dynamic spawns and scene preloads while preserving single-threaded RHI/Vulkan ownership, zero overhead when unused, 100% NativeAOT/Trim safety, and `0 B/tick` steady-state animation evaluation.
- **Trade-offs:** GPU vertex/index buffer uploads remain on the frame thread (bounded via `MaxAssetCommitsPerFrame`) rather than a dedicated Vulkan transfer queue; multi-queue async GPU upload remains deferred to a future RHI spec if upload latency ever dominates decode latency.

## Alternatives Considered

- **Async Vulkan transfer queue inside `VulkanBackend`/`RHI`:** Rejected — expands Phase 1 RHI threading scope (ADR-0004) when CPU disk I/O and decoding dominate asset load latency.
- **C#-only `Task.Run` file preloading without C++ integration:** Rejected — C# cannot populate `RuntimeApplication`'s C++ `meshResourceMap_`/`materialDataMap_`/`textureDataMap_` or decode `.amesh`/`.amat`/`.atex` artifacts without duplicating `AssetSystem` codecs.
