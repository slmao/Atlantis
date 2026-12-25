# ADR 0345 — Unified Driver Pose Cache, Topology-Maintained Socket Sync & Driven-Part Ownership

- **Status:** Accepted
- **Date:** 2026-12-25 (renumbered `0343 -> 0345` on rebase onto `b6d10811` / PRs #722 & #724)
- **Spec:** [Spec 0311](../specs/0311-animation-v11-unified-pose-and-socket-eval.md)
- **Plan:** [Plan 0311](../plans/0311-animation-v11-unified-pose-and-socket-eval.md)
- **Extends:** ADR 0291, ADR 0313, ADR 0316, ADR 0319, ADR 0338

## Context

`AnimationHost` previously cached joint globals only per socket-hosting entity and never consulted that cache inside `prepareGpuPalette()`, causing every socketed character root to evaluate its skeleton twice per frame (`syncSocketAttachments()` + `prepareGpuPalette()`). Additionally, `syncSocketAttachments()` cleared and rebuilt an `std::unordered_map` every frame (`N` heap allocations), rig-owned child parts accepted direct playback calls whose output was shadowed by the owning root, and runtime callers lacked structured per-frame animation evaluation/cache/socket counters.

## Decisions

- **D1 — Driver-Keyed Pre-IBM Final Pose Cache:** Store pre-IBM skeleton-space global matrices per driving entity (`driverPoseCache_`) keyed by `(driverEntity, meshAsset, skeletonLayoutVersion, driverPoseVersion, globalPoseGeneration, previewKey)`. `ensureDriverGlobals()` is the single evaluation entry point shared by socket queries, `syncSocketAttachments()`, `sampleClipPreview()`, and `prepareGpuPalette()`. Sockets consume pre-IBM globals directly (or remapped via `partToPrimaryJoint` for non-shared parts); `prepareGpuPalette()` applies each mesh/part's inverse bind matrices directly into `SkinMatrix3x4` without re-evaluating clips or FK. Expose `invalidatePoseCache(entity)` for future physics/IK pose writers without scaffolding IK now. Static 60 Hz crowd-cached entities bypass `driverPoseCache_` untouched.
- **D2 — Topology-Maintained Flat Socket Sync Schedule:** Replace per-frame `scratchSocketSyncState_` hash-map DFS with a flat pre-sorted `socketSyncOrder_` (`attachedEntity`, `hostEntity`, `socketIndex`) rebuilt lazily only when socket topology mutates (`setSocket`, `removeSocket`, `attachEntityToSocket`, `detachEntityFromSocket`, `removeEntity`, `clear`). Steady-state `syncSocketAttachments()` performs linear iteration with `0` heap allocations.
- **D3 — Explicit Driven-Part Control Ownership:** Refuse direct playback/pose/stop/preview commands targeting any entity registered as a child part in `partToRigRoot_` (`root != entity`) rather than silently creating shadowed animators or implicitly rewriting caller targets. Read-only queries and sockets mounted on driven parts continue resolving transparently through the owning rig root.
- **D4 — Additive C ABI `v1.23` Animation Telemetry:** Add fixed-layout `AtlantisAnimationStats` (`struct_size`-guarded) and `atlantis_rt_animation_get_stats()` (`ATLANTIS_CAPI_VERSION_MINOR = 23u`), mirrored as `AnimationRuntimeStats` + default `IAnimationView.GetStats()` in `Atlantis.Engine` (graceful fallback on older ABI `< 1.23`) and surfaced in Studio's Debug telemetry card.

## Consequences

- **Positive:** Halves skeleton evaluations for socketed rigs (`128 -> 64` on 64-root benchmark); eliminates per-frame socket sync heap allocations (`2,560 B -> 0 B`); eliminates silent split-brain playback on rig parts; gives runtime & Studio exact visibility into pose evals, cache hits, sockets, and rebuilds.
- **Trade-offs:** Keeps one `std::vector<std::array<float, 16>>` per active dynamic driver root (~4 KiB for a 64-joint skeleton), reusing capacity in place with `0` steady-state allocations; C ABI minor advances `1.22 -> 1.23` (strictly additive).

## Alternatives Considered

1. **Implicitly reroute part playback calls to owning root:** Rejected because calling `playAnimation(armorPart)` silently overriding the whole character's animation hides gameplay bugs when two scripts target different parts of the same rig.
2. **Cache post-IBM skin matrices only:** Rejected because bone sockets require pre-IBM skeleton-space globals and multi-part rigs with differing inverse bind matrices share pre-IBM globals across parts.
