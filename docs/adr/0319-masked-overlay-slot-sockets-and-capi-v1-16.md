# ADR 0319 — Masked Single-Slot Overlay, Pre-IBM Bone Sockets, and Additive C ABI v1.16

- **Status:** Accepted
- **Date:** 2026-12-22
- **Spec:** [Spec 0282](../specs/0282-animation-v1-a5-layers-slots-sockets.md)
- **Plan:** [Plan 0282](../plans/0282-animation-v1-a5-layers-slots-sockets.md)

## Context

Gameplay requires running upper-body one-shot actions (e.g., waving or reloading) on top of continuous locomotion without combinatorial state graphs, cancelling active overlays cleanly on full-body interrupts (such as `Hit`) without mis-firing completion callbacks, and attaching held props to animated bones without skinning-matrix IBM distortion or per-frame cross-language allocations.

## Decision

1. **Additive C ABI v1.16 (`ATLANTIS_CAPI_VERSION_MINOR = 16u`):**
   - Preserve all v1.0–v1.15 structs (`AtlantisAnimationPoseSample`, `AtlantisAnimationPoseCommand`, `AtlantisWaterSurface`) and functions unchanged.
   - Register reusable per-joint float masks once via `atlantis_rt_set_animation_bone_mask(rt, mask_id, weights, count)` instead of sending per-bone weights every frame.
   - Add blittable `AtlantisAnimationLayeredPoseCommand` (144 B: 1–4 base samples + 0–2 overlay samples + `overlay_mask_id` + `overlay_weight` + `overlay_mode = Override`) via `atlantis_rt_submit_animation_layered_poses`, forcing dynamic evaluation when overlay weight `> 0` or sockets are registered while keeping single-clip crowd units on the 60 Hz cache.
   - Add joint query (`atlantis_rt_get_animation_joint_info`) and socket APIs (`atlantis_rt_set_animation_socket`, `atlantis_rt_remove_animation_socket`, `atlantis_rt_get_animation_socket_pose`, `atlantis_rt_attach_entity_to_socket`).
2. **Bit-Preserving Masked Overlay & Pre-IBM Socket Transform (`Atlantis::AssetSystem` & `AnimationHost`):**
   - `applyMaskedSkinPoseOverlay` copies `basePose[j]` verbatim whenever `overlayWeight * maskWeight[j] <= 1e-6f`, guaranteeing zero drift on unmasked lower-body joints.
   - Socket world matrices are computed strictly as `entityWorld * jointGlobals[jointIndex] * localOffset` from forward-kinematics global bone matrices **before** multiplying by `inverseBindMatrix`.
3. **Optional `IAnimationLayerView` & Single Prioritized Overlay Slot (`Atlantis.Engine`):**
   - Add optional `IAnimationLayerView` beside unchanged `IAnimationView` and `IAnimationPoseView`.
   - `AnimatorHost` owns one `UpperBody` overlay slot per entity with fade-in/out, priority preemption, independent `PlaySerial`, `CancelsOverlay` full-body state interruption, and distinct `OnOverlayCompleted` (natural completion only) vs. `OnOverlayEnded` (all reasons).
   - Reject attaching a layered/socket graph to a native host reporting C ABI `< 1.16` with an explicit version error.
4. **Shared Authoring & Automated Mask/Socket Audit (`Atlantis.Animation.Authoring` / CLI / MCP / Editor):**
   - Extend `atlantis.anim_controller/1` & `atlantis.anim_compiled/1` additively with masks, sockets, overlay slot, and `cancelsOverlay`, exposing deterministic out-of-mask bone delta, socket trajectory, and interruption-reason audits across Editor, CLI, and the existing closed 11-tool `Atlantis.Mcp` `anim.*` tier.

## Consequences

- **Positive:** Zero per-bone P/Invoke traffic per tick, exact lower-body pose preservation while waving/reloading, mathematically accurate prop sockets, and unified Human+AI verification of masks, sockets, and interrupts.
- **Trade-offs:** V1 supports one `Override` overlay slot per entity; multi-layer blend graphs and `Additive` blending remain future milestones cleanly extensible atop `overlay_mode`.

## Alternatives Considered

- **Passing 256 joint weights inline in every pose command:** Rejected — inflates command size by >1 KB/entity/tick.
- **Deriving sockets from `SkinMatrix3x4` SSBO:** Rejected — skinning matrices already include `inverseBindMatrix` and cannot place props in bone space.
