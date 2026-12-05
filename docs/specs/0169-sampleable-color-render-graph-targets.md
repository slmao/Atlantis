# Spec 0169 — Sampleable color attachments in RenderGraph

- **Status:** Draft
- **Author:** Codex
- **Created:** 2026-12-05
- **Related Plan:** [Plan 0169](../plans/0169-sampleable-color-render-graph-targets.md)
- **Approval:** Pending
- **Related ADR:** [ADR-0212](../adr/0212-sampleable-offscreen-color-graph-binding.md)

## Summary

Allow a pass in the same RenderGraph execution to read an offscreen color
attachment created with the existing sampled flag. This is the smallest
revision needed to finish the RGBA8 visibility path in
[Spec 0168](0168-screen-space-ambient-occlusion.md).

## Motivation

The locked Bistro terrace obtains the intended depth and visibility targets
but aborts on the first enabled frame. RenderGraph's Guard 2 rejects the
half-resolution visibility target's declared read by the resolve pass and
the full-resolution target's read by forward lighting. The Vulkan backend
already creates sampleable offscreen color images and transitions them to
ShaderRead across separate graph executions. The restriction is in graph
admission. Both visibility images must be read by later passes to implement
the approved AO graph and retain its 1080p memory budget.

## Requirements

- **R1.** The graph admits a color attachment created through the existing
  sampled offscreen factory when a later pass declares an explicit ShaderRead
  usage. The graph records the existing ColorAttachmentOutput-to-ShaderRead
  transition and dependency. The target can be consumed by the existing
  combined sampler binding in that later pass.
- **R2.** Preserve admission behavior for non-sampleable color attachments
  including swapchain targets. Continue rejecting untagged target reads and
  target read usages with states other than ShaderRead. Prohibit declaring
  an attachment-write and consumer read for the same image in one pass.
- **R3.** Preserve the existing resource types, formats and Vulkan factories.
  AO-Off and unrelated graphs must keep their current pass and image outputs.
  Run the applicable Windows performance gate on the final implementation.

## Proposed Design and Architectural Impact

[ADR-0212](../adr/0212-sampleable-offscreen-color-graph-binding.md) defines
the sampleability query and the narrow Graph admission change. It revises
the no-executor-change assumption in [Spec 0168](0168-screen-space-ambient-occlusion.md).
No additional attachment layout, usage mode or descriptor type is introduced.

## Testing & Verification

[Plan 0169](../plans/0169-sampleable-color-render-graph-targets.md) covers
graph schedules, negative cases and validation-layer replay of the previously
failing AO fixture. The visual and performance criteria from Plan 0168 continue
to govern AO.

## Alternatives and Out of Scope

The [ADR](../adr/0212-sampleable-offscreen-color-graph-binding.md) explains
why separate graphs and HDR visibility allocations are outside this correction.
The scope excludes attachment feedback, compute writes, backbuffer sampling,
new formats, generic target pools and descriptor capacity changes.
