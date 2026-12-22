# Spec 0282 — Animation V1 A5: Layered Actions, UpperBody Bone Masks, One-Shot Slots & Bone Sockets

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Plan:** [Plan 0282](../plans/0282-animation-v1-a5-layers-slots-sockets.md)
- **ADR:** [ADR 0319](../adr/0319-masked-overlay-slot-sockets-and-capi-v1-16.md)

## Problem

Animation V1 A4 delivers continuous 1D locomotion and batched multi-clip pose submission, but characters still cannot perform upper-body one-shot actions (e.g., waving or reloading) while running without combinatorial state explosion (`IdleWave`, `WalkWave`, `RunWave`), cannot protect lower-body leg poses via weighted bone masks, cannot cleanly cancel overlays on full-body interrupts (such as `Hit`) without mis-firing completion events, and cannot attach held props to animated bone sockets computed from pre-IBM global joint transforms.

## Goals

- **R1 — Native Masked Overlay Blend, Bone Sockets & Additive C ABI v1.16:** Add subtree bone-mask builder (`buildSubtreeBoneMask`), bit-preserving masked overlay TRS blend (`applyMaskedSkinPoseOverlay`, zero delta on weight-0 joints), and pre-IBM forward-kinematics socket transform evaluation (`evaluateSocketWorldMatrix`) in `Atlantis::AssetSystem`; add host-managed bone masks, layered pose submission (`submitAnimationLayeredPoses`), bone sockets, entity-to-socket attachment sync, and dynamic-path enforcement in `AnimationHost`; export strictly additive C ABI v1.16 (`ATLANTIS_CAPI_VERSION_MINOR = 16u`).
- **R2 — C# Single Overlay Slot, Bone Masks, Sockets & Optional `IAnimationLayerView`:** Add optional `IAnimationLayerView` capability interface beside untouched `IAnimationView` and `IAnimationPoseView` (implemented on `HeadlessAnimationView` and `LiveAnimationView`, with explicit C ABI `>= 1.16` guard); extend `AnimationGraphBuilder` / `AnimationGraph` / `AnimatorHost` / `AnimationGraphLoader` with bone masks, sockets, `CancelsOverlay` state flags, and a single prioritized `UpperBody` one-shot overlay slot supporting fade-in/out, independent `PlaySerial`, `CanPlayOverlaySlot` / status queries, and exact termination reasons (`Completed`, `PreemptedByHigherPriority`, `CancelledByFullBodyState`, `CancelledByRequest`) guaranteeing cancelled slots never emit completion events.
- **R3 — Authoring, Simulator, Layer/Socket Audit, CLI & MCP Parity:** Extend `atlantis.anim_controller/1` & `atlantis.anim_compiled/1` with backward-compatible bone masks, sockets, overlay slot, and `CancelsOverlay`; add undoable lock/scope-checked authoring operations (`SetBoneMask`, `RemoveBoneMask`, `SetSocket`, `RemoveSocket`, `SetOverlaySlot`), `AnimationInputScript` slot actions, full simulator parity, automatic out-of-mask bone delta / socket trajectory / interruption reason auditing, and dual-version comparison exposed through `AnimationAuthoringServer`, `Atlantis.Animation.Cli`, and mode-gated `Atlantis.Mcp` (preserving the closed 11-tool `anim.*` tier).
- **R4 — Editor Skeleton Tree, Mask Painting, Socket Preview & Slot Testing:** Extend `AnimationControllerWorkspaceModel` and `AnimationEditorWindow` Controller tab with skeleton-tree mask weight toggling, subtree mask generation, live socket world preview, and interactive slot play/cancel testing.

## Non-Goals

- Multi-layer arbitrary blend graphs, Additive layer mode (V1 ships `Override`), full Unreal Montage timelines, IK, Root Motion physics collision, or shader/descriptor/.askin/.aanim changes.

## Architectural Impact

- **C++ AssetSystem / Runtime / C ABI v1.16:** Strictly additive (`ATLANTIS_CAPI_VERSION_MINOR = 16u`); all existing C ABI v1.0–v1.15 structs/functions, `.askin`/`.aanim` formats, Vulkan shaders, and RenderGraph passes remain untouched.
- **Managed Boundaries:** Preserved (ADR 0308); `IAnimationLayerView` is optional beside untouched `IAnimationView` & `IAnimationPoseView`; zero new NuGet packages.
- **ADR:** [ADR 0319](../adr/0319-masked-overlay-slot-sockets-and-capi-v1-16.md).
