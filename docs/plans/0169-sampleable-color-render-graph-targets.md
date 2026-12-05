# Plan 0169 — Sampleable color attachments in RenderGraph

- **Spec:** [Spec 0169](../specs/0169-sampleable-color-render-graph-targets.md)
- **Status:** Draft
- **Author:** Codex
- **Joint Human Review:** Pending
- **ADR:** [ADR-0212](../adr/0212-sampleable-offscreen-color-graph-binding.md)

## Objective

Allow the approved AO graph to name its two visibility read dependencies
with current RHI storage and deterministic resource transitions.

## Milestones

1. Expose a read-only sampleability query on RenderTarget, default false.
   Implement it for Vulkan offscreen borrows by forwarding the existing
   sampled creation flag. Swapchain targets continue to report false.
2. Refine Guard 2 to accept explicit ShaderRead on a sampleable target
   following a distinct writer, with the graph's existing transition.
   Keep the current fast path for targets with no declared read.
3. Verify isolated graph ordering, Vulkan execution and the open AO PR.
   Carry 0168's final PC performance sampling and visual review through its
   implementation PR once both designs are approved and merged.

## Expected Files

`src/rhi/include/atlantis/rhi/render_target.h`, Vulkan offscreen target
and its borrowed implementation, `src/render_graph/src/execution.cpp`
and its guard declaration, and focused RenderGraph and Vulkan integration
tests. Follow [Plan 0168](0168-screen-space-ambient-occlusion.md) for the
existing shader and renderer work.

## Verification

- [ ] R1. Add a write-then-ShaderRead color test recording exact order and
  transitions. Run on a Vulkan sampled RGBA8 target and check validation.
- [ ] R2. Retain existing write-only mock tests and add invalid untagged,
  other-state and same-pass read cases. Confirm swapchain remains write-only.
- [ ] R3. Use the unchanged default-Off fixtures, PC Vulkan and formal
  performance gates from 0168. Validate both AO visibility reads in a frame.
  Preserve the original abort as the reproducer.

## Rollback and Definition of Done

Keep the AO-dependent renderer path out of main until the correction and the
0168 implementation pass review. Reverting this change requires disabling its
dependent AO graph first. Follow the [Definition of Done](../process/definition-of-done.md).
