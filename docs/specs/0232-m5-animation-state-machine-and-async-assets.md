# Spec 0232: Animation State Machine, Animation Events & Async Asset Loading (M5-4)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0232](../plans/0232-m5-animation-state-machine-and-async-assets.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0004](../adr/0004-phase1-threading-baseline.md), [ADR 0043](../adr/0043-asset-system-module-boundary.md), [ADR 0252](../adr/0252-companion-skin-animation-artifacts-and-host-skinning-path.md), [ADR 0256](../adr/0256-runtime-scene-switching-and-versioned-save-store.md), [ADR 0270](../adr/0270-sparse-set-queries-deterministic-system-scheduler-and-event-bus.md), [ADR 0273](../adr/0273-animation-state-machine-and-two-stage-async-asset-loading.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **M5-4** as two cohesive gameplay systems built over existing `AnimationHost`, `EventBus`, `SystemScheduler`, and `Atlantis::AssetSystem`:

1. **Reflection-Free Animation State Machine & Animation Events (`R1`, pure-managed `Atlantis.Engine`):** Add an immutable `AnimationGraph` (`Bool`/`Int`/`Float`/`Trigger` parameters, `AnyState` & state transitions with crossfade durations and `HasExitTime`, deterministic timeline events) and batched `AnimatorHost` (`SystemScheduler.AddAnimators`) emitting zero-allocation `AnimationEvent` and `AnimationStateChangedEvent` onto `IGameContext.Events`, driving `IAnimationView.Play(..., blendDurationSeconds)` with `0 B/tick` steady state and zero C++ animation changes.
2. **Two-Stage Async Asset Loading, Cancellation & Ref-Counted Release (`R2`, `RuntimeHost` + `atlantis_runtime_capi` v1.7 + `Atlantis.Engine`):** Add a lazily spawned background CPU decode worker (`AsyncAssetLoader`) inside `Atlantis::RuntimeHost` that reads/decodes catalog `Mesh` (+ optional `.askin`/`.aanim`/pick geometry), `Material` (+ referenced `.atex` textures), and `Scene` preloads off the frame thread, commits GPU resources strictly on the frame thread with per-frame commit budgeting, supports explicit cancellation, scene-switch auto-cancellation, ref-counted resource release, and clean worker join on shutdown, exposed via additive C ABI v1.7 and `IGameContext.Assets` (`IAssetLoader` + deterministic `HeadlessAssetLoader`).
3. **Verification & Timing Guarantees (`R3`):** Prove deterministic animation state/event replay parity across Headless and Live Vulkan, `0 B/tick` steady-state allocations, and strict ordering across async load, cancel, scene switch, instantiation (`Commands.Spawn`), release, and teardown (`VVL_HITS=0`, performance gate clean).

## Problem & Goals

- Games currently hand-manage animation clips via ad hoc `IAnimationView.Play(...)` calls and lack parameter-driven state transitions, exit-time chaining, or timeline events (footsteps, hit frames, VFX cues).
- Dynamic entity spawning (`Commands.Spawn(mesh, material)`) and `switchToCatalogScene` currently read and decode uncached `.amesh`/`.amat`/`.atex`/`.ascene` artifacts synchronously on the frame thread, hitching rendering and giving gameplay no way to preload, cancel, or release dynamic assets.
- **Goals:** Keep animation state machines 100% reflection-free, AOT/Trim-safe, deterministic across replays, and allocation-free; move disk I/O + CPU asset decoding off the frame thread while strictly preserving single-threaded Vulkan/RHI ownership (ADR-0004) and zero overhead when unused.

## Non-Goals

- No visual node-graph animation editor UI, blend trees (1D/2D/IK), or root-motion extraction in M5-4.
- No multi-threaded Vulkan command recording, transfer-queue GPU uploads, or changes to `RHI`, `RenderGraph`, `Renderer`, `VulkanBackend`, `AssetSystem`, `World`, `Remote`, `EditorApp`, or `shaders/`.
- No async `.wav` streaming changes (audio stays on existing `IAudioView`) or NuGet additions.

## Requirements

- **R1 — Reflection-Free `AnimationGraph`, `AnimatorHost` & `EventBus` Events:**
  - Define immutable `AnimationGraph` built via `AnimationGraphBuilder` with typed parameters (`AnimationParamKind`: `Bool`, `Int`, `Float`, `Trigger`) addressed by `AnimationParamId` (integer index for `0 B/tick` runtime access), states (`AnimationStateDef`: `Name`, `ClipName`, `Loop`, `Speed`, sorted `AnimationTimelineEventDef(NormalizedTime, EventId, Payload)`), and transitions (`AnimationTransitionDef`: `FromStateIndex` or `AnimationGraph.AnyStateIndex`, `ToStateIndex`, `BlendDurationSeconds`, `HasExitTime`, `ExitTimeNormalized`, `Priority`, `CanTransitionToSelf`, pure-value `AnimationCondition` list). `Build()` fails fast on empty graphs, duplicate names, unknown targets, non-finite numbers, or mismatched operator/parameter kinds.
  - Define `AnimatorHost` (`Attach(EntityGuid, AnimationGraph)`, `Detach`, `Count`, `SetBool`/`SetInt`/`SetFloat`/`SetTrigger`/`ResetTrigger`/`GetBool`/`GetInt`/`GetFloat`, `ForceState`, `TryGetState`, `Step`, `ResetForSceneTransition`, `Shutdown`) synced with native `Exists|Active` via **at most 1 batched `IWorldView.GetEntityStates` call/tick** (`0 B/tick` steady state).
  - Transition & event semantics: evaluate `AnyState` then current-state transitions in `(Priority, DefinitionOrder)` order; execute at most 1 transition per entity per tick; consume triggered `Trigger` parameters on transition; invoke `IAnimationView.Play` only on state entry/transition (passing `BlendDurationSeconds`); emit `AnimationStateChangedEvent` and timeline `AnimationEvent` onto `IGameContext.Events` with exact interval/loop-wrap crossing semantics (no double-firing or missed boundary events).
  - Add `SystemScheduler.AddAnimators(AnimatorHost host, int order = 0, bool stepAnimationView = true)` registering `Atlantis.Animator` in `SystemPhase.FixedPostPhysics` (with automatic `OnSceneLoaded` reset and `OnShutdown` teardown). Upgrade `HeadlessAnimationView.Play` to reuse `AnimatorEntry` in place (`0 B/tick` steady transitions).
- **R2 — Two-Stage Async Asset Loading, Cancellation & Ref-Counted Release:**
  - Add `AsyncAssetLoader` inside `Atlantis::RuntimeHost` (`src/runtime/`):
    - **Lazy worker:** Zero background threads spawned until the first async load request; `RuntimeApplication::shutdown()` stops and joins the worker **before** `device_->waitIdle()` and GPU teardown.
    - **Off-thread CPU decode (ADR-0043):** Worker thread runs read-only `AssetSystem` catalog/file decoding for `Mesh` (`.amesh` + optional pick geometry + optional companion `.askin`/`.aanim`), `Material` (`.amat` + missing referenced `.atex` textures), and `Scene` preload (`ValidatedSceneData` + missing CPU meshes/materials/textures), checking an atomic `cancelled` flag between sub-steps. Never touches `rhi::Device`, `World`, or `Renderer`.
    - **Frame-thread commit & ref-counting (ADR-0004):** `RuntimeApplication::pumpAsyncAssetLoads(uint32_t maxCommits)` runs between frames, discarding cancelled or stale-generation payloads and uploading ready CPU payloads onto `meshResourceMap_`, `pickGeometry_`, `materialDataMap_`, `textureDataMap_`, `animationHost_` (via additive `registerMeshResource` / `unregisterMeshResource`), and preloaded-scene cache while incrementing explicit per-asset pin counts (`dynamicAssetPins_`). `switchToCatalogScene` reuses any preloaded `ValidatedSceneData` and already-resident GPU resources.
    - **Lifecycle & release:** Status transitions strictly follow `Pending -> Loading -> Ready | Failed | Cancelled` and `Release -> Released` (idempotent). Explicit `Cancel(handle)` aborts `Pending`/`Loading` without GPU upload; committed `performSceneSwap` auto-cancels in-flight requests where `cancelOnSceneSwitch == true` while preserving cross-scene preloads (`cancelOnSceneSwitch == false`, default for `Scene` preload). `Release(handle)` cancels if in-flight or decrements pin counts if `Ready`, safely destroying unreferenced GPU resources (using `device_->waitIdle()` only when actually releasing GPU objects, never freeing an asset still referenced by live `Renderable` entities).
  - Bump `atlantis_runtime_capi` additively to **v1.7 (`1.7.0`)** (`ExpectedAbiMinor = 7`) adding `AtlantisAsyncAssetKind`, `AtlantisAssetLoadStatus`, and 6 C11 functions: `atlantis_rt_asset_load_async`, `atlantis_rt_asset_pump_loads`, `atlantis_rt_asset_get_status`, `atlantis_rt_asset_cancel`, `atlantis_rt_asset_release`, `atlantis_rt_asset_is_resident`.
  - Expose `IAssetLoader` on `IGameContext.Assets` (defaulting to `EmptyAssetLoader.Instance`), `GameHostOptions.MaxAssetCommitsPerFrame` (default `4`), `LiveAssetLoader` pumped automatically between frames in `GameHost`, and deterministic tick-driven `HeadlessAssetLoader` pumped at fixed-tick boundaries in `ReplayRunner` (`0 B/tick` steady state when idle).
- **R3 — Verification:**
  - C++ Catch2 test (`tests/runtime/async_asset_loader_tests.cpp`) verifying lazy zero-thread default, async CPU decode, early cancellation, invalid-GUID failure, and clean shutdown join.
  - C# CTests `csharp: engine anim-sm-async-assets` (headless matrix: state machine, events, loop wrap, single-call `GetEntityStates`, `0 B/tick` steady allocs, async load/cancel/scene-switch/rollback/ref-count release) and `csharp: engine live-anim-sm-async-assets` (live Vulkan: Headless vs Live bit-identical animation state/event parity on real glTF animation, background async mesh/material/scene preload, cancel, spawn/destroy/release, scene-switch auto-cancel, `VVL_HITS=0`).

## Design

```mermaid
flowchart LR
    SM["AnimatorHost (FixedPostPhysics)"] -->|"1 batched GetEntityStates/tick"| WV["IWorldView"]
    SM -->|"Play(clip, blend) on transition"| AV["IAnimationView / AnimationHost"]
    SM -->|"AnimationEvent / StateChanged (0 B)"| EB["IGameContext.Events"]
    AL["IGameContext.Assets (C ABI v1.7)"] -->|"Enqueue job"| BG["AsyncAssetLoader Worker (CPU AssetSystem only)"]
    BG -->|"Completed CPU payload (atomic cancel)"| FT["RuntimeApplication::pumpAsyncAssetLoads (Frame Thread)"]
    FT -->|"Budgeted GPU upload + pin count"| GPU["mesh/material/texture/animation maps"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0273](../adr/0273-animation-state-machine-and-two-stage-async-asset-loading.md) (authorizing the pure-managed `AnimationGraph`/`AnimatorHost` layering over `IAnimationView` + `EventBus`, the two-stage CPU-worker / frame-thread-commit `AsyncAssetLoader` inside `Atlantis::RuntimeHost` obeying ADR-0004 & ADR-0043, and additive `atlantis_runtime_capi` v1.7).

## Alternatives Considered

- **C++ animation state machine in `AnimationHost`:** Rejected — duplicates gameplay parameter/event wiring across C ABI without benefit since `AnimationHost` already performs native skeletal/rigid evaluation and crossfade blending.
- **Multi-threaded Vulkan transfer-queue uploads from worker thread:** Rejected — violates ADR-0004's caller-thread-only `rhi::Device` invariant and would require RHI/Vulkan Backend redesign; off-thread CPU disk I/O + decoding with budgeted frame-thread GPU commit eliminates the dominant hitch with zero RHI/Renderer changes.

## Verification Plan

1. **C++ Runtime Tests:** `atlantis_runtime_tests` (including new `async_asset_loader_tests.cpp`) passes 100% in Debug and Release.
2. **C# Full Suite (`ctest -L csharp`):** All 56 C# suites pass 100% (`VVL_HITS=0`, `csharp: rules` PASS), including `anim-sm-async-assets` and `live-anim-sm-async-assets`.
3. **Release SDK & Performance Gate:** Release `atlantis_csharp_engine_tests_native` & `atlantis_windows_sdk_dist` build/stage cleanly; run `atlantis_runtime --gate --applies` (expected `applies: true` due to `src/runtime/**`) and execute `atlantis_runtime --gate --json` on the Release candidate.
