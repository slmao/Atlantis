# Spec 0311: Animation V1.1 Batch 5 — Unified Final Pose Cache, Zero-Alloc Socket Sync & Driven-Part Ownership

- **Status:** Approved
- **Approved:** 2026-12-25 (joint Human Review sign-off by slmao; renumbered `0309/0343 -> 0311/0345` on rebase onto `b6d10811` / PRs #722 & #724)
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-25
- **Related Plan(s):** [Plan 0311](../plans/0311-animation-v11-unified-pose-and-socket-eval.md)
- **Related ADR(s):** [ADR 0345](../adr/0345-unified-driver-pose-cache-topology-socket-sync-and-part-ownership.md) (Accepted; extends ADR 0291, ADR 0313, ADR 0316, ADR 0319, ADR 0338)

## Problem

1. **Duplicate skeleton evaluation across sockets and GPU skinning:** In `RuntimeApplication`, `syncSocketAttachments()` runs before `prepareGpuPalette()`. `evaluateSocketWorldPose()` evaluates `sampleCurrentSkinnedPose` + `computeSkinMatrices`, and `prepareGpuPalette()` then re-evaluates `evaluateSkinnedPoseToPalette()` unconditionally — doubling CPU skeleton work (`128` evaluations instead of `64` for 64 socketed roots).
2. **Per-frame heap allocations in socket sync:** `syncSocketAttachments()` calls `scratchSocketSyncState_.clear()` and rebuilds an `std::unordered_map` DFS table every frame, causing `N` heap allocations per frame (`64` allocs / `2,560 B` for 64 props).
3. **Ambiguous driven-part playback:** Direct `playAnimation` / `submitAnimationPoses` / `stopAnimation` / `sampleClipPreview` calls on a skinned child part already owned by a `CharacterRig` silently succeed and create dead animators while `skinBindingForEntity()` still renders the owning root's palette.
4. **Incomplete animation runtime telemetry:** Runtime callers and Studio lack a compact per-frame telemetry readout distinguishing active driving roots, actual primary skeleton evaluations, cache hits, socket attachments, and topology rebuilds.

## Goals

- Unify final pre-IBM skeleton-space global matrix caching per driving root so `syncSocketAttachments()` and `prepareGpuPalette()` share one evaluation per unchanged pose version (at most `N` primary evaluations for `N` active roots).
- Maintain a pre-sorted topological socket sync schedule rebuilt only on topology mutation, achieving `0` steady-state heap allocations during both `syncSocketAttachments()` and `prepareGpuPalette()`.
- Refuse direct playback/pose/stop/preview mutations on rig-owned driven parts with a diagnostic pointing to the owning rig root.
- Expose `AnimationHostStats`, additive C ABI `v1.23` (`atlantis_rt_animation_get_stats`), `Atlantis.Engine` `AnimationRuntimeStats`, and a compact Studio Debug telemetry card.

## Non-Goals

- Changing `.askin` / `.aanim` v1 binary formats, Vulkan shaders, RHI, RenderGraph, or `atlantis.remote/1`.
- Implementing IK, Root Motion, Ragdoll, or 2D BlendTrees (only an explicit `invalidatePoseCache(entity)` hook is added for future pose writers).
- Adding NuGet packages or making `Atlantis.Engine` depend on `Atlantis.Animation.Authoring`.

## Requirements

- **R1 (Unified Driver Pose Cache):** `AnimationHost` caches pre-IBM skeleton-space global joint matrices keyed by `(driverEntity, meshAsset, skeletonLayoutVersion, driverPoseVersion, globalPoseGeneration, previewKey)`. Both `evaluateSocketWorldPose()` / `syncSocketAttachments()` and `prepareGpuPalette()` read and populate this cache via one shared path. Sockets read pre-IBM globals directly (remapped via `partToPrimaryJoint` for non-shared parts); `prepareGpuPalette()` applies each mesh/part's inverse bind matrices directly to `SkinMatrix3x4`. World-matrix-only changes recompute only socket world matrices (`0` skeleton evaluations). Cache invalidates on clip step, play/pose/stop/mask/preview changes, rig/mesh rebinding, and explicit `invalidatePoseCache(entity)`.
- **R2 (Topology-Maintained Zero-Alloc Socket Sync):** Maintain flat pre-sorted `socketSyncOrder_` rebuilt lazily only when `setSocket`, `removeSocket`, `attachEntityToSocket`, `detachEntityFromSocket`, `removeEntity`, or `clear` mutates topology. Steady-state `syncSocketAttachments()` and `prepareGpuPalette()` perform `0` heap allocations across single-prop roots, multi-prop roots, multi-hop chains (`Host -> PropA -> PropB`), and 1K crowd + 1 dynamic hero.
- **R3 (Driven-Part Control Ownership):** Refuse `playAnimation`, `playAnimationByClipId`, `playAnimationBatch`, `submitAnimationPoses`, `submitAnimationLayeredPoses`, `stopAnimation`, and `sampleClipPreview` when targeted at an entity owned in `partToRigRoot_` (`root != entity`), logging a warning naming the owning rig root. Read-only queries and part-hosted sockets continue routing through the owning rig root.
- **R4 (Runtime Telemetry & C ABI `v1.23`):** Expose `AnimationHostStats` (`activeRoots`, `crowdCachedEntities`, `sharedPaletteParts`, `framePoseEvaluations`, `framePoseCacheHits`, `registeredSockets`, `activeSocketAttachments`, `socketOrderRebuilds`, `crowdBakeCount`, `totalPoseEvaluations`, `totalPoseCacheHits`, `paletteCapacityBytes`) via `AnimationHost::stats()`, additive C ABI `v1.23` (`AtlantisAnimationStats` + `atlantis_rt_animation_get_stats`), `Atlantis.Engine` `AnimationRuntimeStats` + default `IAnimationView.GetStats()`, and a compact Studio Debug telemetry card (`AnimRuntimePerfSnapshot`).
- **R5 (Verification):** Native tests prove 64 roots × 13 parts + 64 props (`<= 64` evaluations, `0` steady allocs, `832` shared parts), world-move-only (`0` evals, `0` allocs), 2 props on 1 root, multi-hop socket chains, preview override + gameplay return, driven-part refusal, 1K crowd + 1 hero regression, C ABI `v1.23` layout/stats, and managed/Editor telemetry checks.

## Architectural Impact

**Yes** — unifies `AnimationHost` pose evaluation/caching across socket sync and GPU skinning, enforces driven-part ownership, and adds C ABI `v1.23` animation telemetry; recorded in [ADR 0345](../adr/0345-unified-driver-pose-cache-topology-socket-sync-and-part-ownership.md). Zero `.askin`/`.aanim`/shader/RHI/RenderGraph/NuGet changes.
