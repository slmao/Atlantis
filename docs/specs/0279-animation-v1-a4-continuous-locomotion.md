# Spec 0279 — Animation V1 A4: Continuous Locomotion (1D Blend Motion, Shared Gait Phase, Batched Pose Submission & A/B Compare)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Plan:** [Plan 0279](../plans/0279-animation-v1-a4-continuous-locomotion.md)
- **ADR:** [ADR 0316](../adr/0316-batched-pose-submission-capi-v1-14-and-1d-blend-motion.md)

## Problem

Animation V1 A3 delivers discrete single-clip states (`Idle -> Walk -> Run`), compiled packages, CLI/MCP co-authoring, and a Graph Editor. Continuous locomotion still suffers from discrete walk/run pops, phase desync across clips of different durations, duplicate footstep events during blended movement, and no batched multi-clip pose submission path from C# into C++ `AnimationHost` / GPU skinning.

## Goals

- **R1 — Native Multi-Clip Pose Blend & Additive C ABI v1.14:** Add normalized multi-clip TRS pose blending (`blendSkinPosesMulti`) in `Atlantis::AssetSystem`, batched multi-clip pose submission (`submitAnimationPoses`) with explicit time-ownership isolation (`poseDriven` entities skipped by `stepAnimations` and protected from conflicting direct `playAnimation` writes) and dynamic-path enforcement (`forceDynamic` / multi-sample bypasses crowd cache while preserving single-clip crowd caching) in `AnimationHost`, and additive C ABI v1.14 (`atlantis_rt_submit_animation_poses`).
- **R2 — C# 1D BlendTree Motion, Shared Gait Phase & Master-Track Events:** Extend `AnimationGraphBuilder` / `AnimationGraph` / `AnimatorHost` / `AnimationGraphLoader` with `Blend1D` state motions driven by a Float parameter, shared normalized gait phase synchronization across active children, deduplicated `SharedPhaseTrack` / `DominantChildOnly` events, smooth SingleClip/Blend1D crossfade submission via optional `IAnimationPoseView` (zero breaking change to `IAnimationView`, clear ABI-version check on older native hosts), and zero steady-state allocations.
- **R3 — Authoring, Simulator, A/B Compare, CLI & MCP Parity:** Extend `atlantis.anim_controller/1` & `atlantis.anim_compiled/1` with backward-compatible 1D blend motion fields, validation (duplicate/non-finite thresholds, `< 2` children, non-Float parameter), `CreateContinuousLocomotionTemplate` (`Idle <-> Move(Walk@1.5, Run@4.5)` with low-speed hysteresis), undoable blend-child authoring operations, `AnimationControllerSimulator.Compare` A/B tick-diff reporting (weights, phase, duplicate events), `Atlantis.Animation.Cli compare`, and `anim.compare` in mode-gated `Atlantis.Mcp`.
- **R4 — Editor Move Threshold Axis & Weight Preview:** Extend `AnimationControllerWorkspaceModel` and `AnimationEditorWindow` Controller tab with 1D blend threshold editing, non-mutating parameter preview slider showing live child weights/sample times/phase alignment, and A/B comparison support.

## Non-Goals

- 2D Blend Spaces, Additive layers, UpperBody masks/slots/sockets (Milestone A5), Root Motion physics collision, IK, or shader/descriptor changes.

## Architectural Impact

- **C++ AssetSystem / Runtime / C ABI v1.14:** Additive `blendSkinPosesMulti`, `AnimationHost::submitAnimationPoses`, and C ABI v1.14 (`ATLANTIS_CAPI_VERSION_MINOR = 14u`); all existing C ABI structs, `.askin`/`.aanim` formats, Vulkan shaders, and RenderGraph passes remain untouched.
- **Managed Boundaries:** Preserved (ADR 0308); `IAnimationPoseView` is an optional capability interface beside unchanged `IAnimationView`; zero new NuGet packages.
- **ADR:** [ADR 0316](../adr/0316-batched-pose-submission-capi-v1-14-and-1d-blend-motion.md).
