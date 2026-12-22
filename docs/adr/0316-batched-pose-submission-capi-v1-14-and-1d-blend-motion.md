# ADR 0316 — Batched Multi-Clip Pose Submission (C ABI v1.14) and 1D Continuous Blend Motion

- **Status:** Accepted
- **Date:** 2026-12-22
- **Spec:** [Spec 0279](../specs/0279-animation-v1-a4-continuous-locomotion.md)
- **Plan:** [Plan 0279](../plans/0279-animation-v1-a4-continuous-locomotion.md)

## Context

Continuous locomotion requires blending multiple animation clips at arbitrary normalized gait phases per tick (`Walk`/`Run` 1D blend plus state transition crossfade) while keeping C# responsible for state/clock/event determinism, C++ responsible for skeletal TRS sampling & GPU skinning palettes, and existing single-clip crowd caching (`ADR 0291`) intact.

## Decision

1. **Additive C ABI v1.14 Batched Pose Submission (`atlantis_rt_submit_animation_poses`):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` from `13u` to `14u`; preserve every existing struct layout and function signature unchanged.
   - Add fixed-size blittable `AtlantisAnimationPoseSample` (16 B: `clip_index`, `time_seconds`, `weight`, `flags`) and `AtlantisAnimationPoseCommand` (96 B: `struct_size`, `entity`, `sample_count` in `0..4`, `flags` with bit 0 = `force_dynamic_path`, `samples[4]`, `reserved`).
   - Submitting `sample_count > 0` transitions an entity into explicit C#-clocked `poseDriven` mode: `AnimationHost::stepAnimations` skips `poseDriven` entities, direct `playAnimation`/`playAnimationBatch` refuses conflicting writes until released (`sample_count == 0` or `stopAnimation`), and `prepareGpuPalette` routes multi-sample or `force_dynamic_path` commands to dynamic evaluation while preserving 60 Hz static crowd caching for steady single-clip crowd units.
2. **Normalized Multi-Clip TRS Blending (`Atlantis::AssetSystem`):**
   - Add `blendSkinPosesMulti` in `animation_eval.h/.cpp` accumulating weighted local TRS samples with shortest-path hemisphere quaternion alignment and normalized weights, preserving existing single-clip and 2-pose math.
3. **Optional `IAnimationPoseView` & 1D Gait-Synchronized Motion (`Atlantis.Engine`):**
   - Expose `SubmitPoses(ReadOnlySpan<AnimationPoseCommand>)` on a separate optional `IAnimationPoseView` capability interface implemented by `HeadlessAnimationView` and `LiveAnimationView`, avoiding breaking changes to `IAnimationView`.
   - Extend `AnimationGraphBuilder` with `AddBlend1DState`, advancing a shared normalized gait phase by weighted clip duration so `Walk`/`Run` transitions stay phase-aligned and emit exactly one footstep per stride via `SharedPhaseTrack` (or `DominantChildOnly`).
   - Reject attaching a `Blend1D` graph to a native host reporting C ABI `< 1.14` with an explicit version diagnostic while allowing legacy single-clip graphs to run unchanged.
4. **Shared A/B Speed-Curve Comparison:**
   - Extend `AnimationControllerSimulator` with deterministic `Compare(docA, docB, script)` reporting per-tick state, weight, phase, and duplicate-event diffs, surfaced identically via `AnimationAuthoringServer` (`anim.compare`), `Atlantis.Animation.Cli compare`, mode-gated `Atlantis.Mcp` (`anim.compare`, 11 closed `anim.*` tools), and `AnimationControllerWorkspaceModel`.

## Consequences

- **Positive:** Zero per-bone or string-lookup boundary crossings; smooth continuous locomotion & crossfades share the existing Vulkan skinning SSBO and crowd cache; Editor, CLI, MCP, Headless, and Live share identical 1D math.
- **Trade-offs:** Inline sample cap is 4 clips per entity per command (covers 2-clip Blend1D crossfading into another 2-clip Blend1D; A5 overlay slot will extend cleanly via additive mask/overlay fields or slot struct).

## Alternatives Considered

- **Evaluating skeletal matrices in C#:** Rejected — duplicates C++ TRS/skin math and breaks single-source-of-truth CPU/GPU pose evaluation.
- **Replacing `IAnimationView.Play` signature:** Rejected — breaks existing game modules and A0–A3 tests.
