# Plan 0330: RenderGraph Transient HDR Memory Aliasing and Load-In-Place Post-Processing

- **Spec:** [Spec 0330](../specs/0330-render-graph-hdr-memory-aliasing-and-inplace-load.md)
- **Status:** Approved
- **Author:** slmao (drafted with Antigravity)
- **Joint Human Review:** slmao, 2026-12-27 (approved Spec 0330, ADR 0364, and Plan 0330; authorized implementation through verification and PR)

## Objective

Implement `CompiledGraph` lifetime analysis + transient slot coloring, `HdrColorTarget` physical aliasing and `AttachmentLoad::Load` support across `RHI`/`Vulkan Backend`/`RenderGraph`, and migrate `SceneRenderPipeline` + `Renderer` to the transient HDR pool and copy-free in-place post passes.

## Milestones / Task Breakdown

1. **RHI + Vulkan Backend (`HdrColorTarget` `AttachmentLoad::Load` & Self-Barrier — R3):**
   - Add optional `AttachmentLoad colorLoad = AttachmentLoad::Clear` parameter to `CommandList::beginRendering(HdrColorTarget&, ...)` overloads (`command_list.h`, `vulkan_command_list.{h,cpp}`).
   - Map `colorLoad` to `VK_ATTACHMENT_LOAD_OP_LOAD` / `CLEAR` and support `transitionResource(HdrColorTarget&, ColorAttachmentOutput, ColorAttachmentOutput)` with `COLOR_ATTACHMENT_WRITE → COLOR_ATTACHMENT_READ|WRITE` memory barrier.
   - Add Vulkan unit + GPU readback test verifying two sequential HDR passes where Pass 2 preserves Pass 1 output via `AttachmentLoad::Load` (VVL clean).
2. **RenderGraph Lifetime Analysis, Slot Coloring & Physical HDR Aliasing (R1, R2):**
   - Compute `CompiledResourceLifetime` (`firstPass`, `lastPass`, `used`) in `compile_algorithm.cpp` and expose `CompiledGraph::resourceLifetime()` + `assignTransientSlots()`.
   - Update `render_graph::execute()` (`execution.cpp`): add `physicalHdrState` map, widen Guard 3 to allow `AttachmentLoad::Load` on `hdrColorTarget` (both cross-graph and intra-graph sequential handoff), validate disjoint lifetimes vs valid in-place handoff (rejecting overlapping reads/writes on the same physical `HdrColorTarget*`), and emit transitions from `physicalHdrState[ptr]` (including `ColorAttachmentOutput → ColorAttachmentOutput` when `AttachmentLoad::Load` continues an in-place HDR attachment).
   - Add comprehensive RenderGraph unit tests covering lifetimes, chromatic slot assignment, valid aliasing, in-place load, and invalid overlap/hazard assertions.
3. **`SceneRenderPipeline` Transient HDR Pool & `Renderer` Wiring (R4, R5):**
   - Add `TransientHdrPool` to `SceneRenderView` (`scene_render_pipeline.{h,cpp}`, `deferred_frame.cpp`, `view_effects.cpp`, `bloom.cpp`, `specular_gi.cpp`), removing redundant dedicated full-res transient `HdrColorTarget` allocations while preserving `taa_history[0..1]` and sub-res pyramids.
   - Update `Renderer::drawFrame()` (`renderer.cpp`) to collect active single-frame full-res HDR logical resources, bind physical targets from `TransientHdrPool` via `assignTransientSlots()`, and switch `projected_decals`, `vfx_soft_particles`, and non-TAA `DeferredBlend` to copy-free `AttachmentLoad::Load` in-place rendering (preserving copy-into-aliased-slot when `postColor` is `taa_history[curr]`).
   - Update memory budget accounting (`extra_bytes` / `gross_bytes` / `peak_bytes` diagnostics) to reflect true pooled VRAM.
4. **Verification, Golden Parity & RenderDoc Audit:**
   - Run `tests/render_graph/`, `tests/vulkan_backend/`, `tests/renderer/`, and `tests/image_regression/` with Vulkan Validation Layers enabled (`0` errors).
   - Rebuild SDK, run Tidefront V0.10, and verify via RenderDoc that full-res HDR targets drop from 11 → 6 (~75 MB saved) and `Projected decals HDR copy` + `VFX soft HDR copy` draws are eliminated with visually identical output.

## Files / Modules Touched (expected)

- `src/rhi/include/atlantis/rhi/command_list.h`
- `src/vulkan_backend/src/{vulkan_command_list.h,vulkan_command_list.cpp}`
- `src/render_graph/include/atlantis/render_graph/{compiled_graph.h,execution.h}`
- `src/render_graph/src/{compile_algorithm.cpp,compiled_graph.cpp,execution.cpp}`
- `src/renderer/include/atlantis/renderer/{renderer.h,scene_render_pipeline.h}` (if pool/diagnostics surface changes)
- `src/renderer/src/{renderer.cpp,scene_render_pipeline.cpp,deferred_frame.cpp,view_effects.cpp,bloom.cpp,specular_gi.cpp}`
- `tests/render_graph/`, `tests/vulkan_backend/`, `tests/renderer/`, `tests/image_regression/`

## Sequencing & Dependencies

M1 (`RHI`/`Vulkan` HDR load + barrier) → M2 (`RenderGraph` lifetimes, slot coloring, physical HDR state tracking & guards) → M3 (`SceneRenderPipeline` transient pool + `Renderer` in-place passes) → M4 (full regression + VVL + RenderDoc validation).

## Verification Checklist

- [ ] Unit tests: `CompiledGraph::resourceLifetime()`, `assignTransientSlots()`, physical HDR aliasing & in-place load valid/invalid cases (`tests/render_graph/`).
- [ ] GPU test: `HdrColorTarget` `AttachmentLoad::Load` preservation and disjoint-lifetime aliased reuse (`tests/vulkan_backend/` / `tests/renderer/`).
- [ ] Full renderer + image regression golden suite passes unchanged (`tests/renderer/`, `tests/image_regression/`).
- [ ] Vulkan Validation Layers clean (`0` errors, `0` sync/layout warnings) across all Deferred + TAA + GI + Water + Decal + VFX + DoF + Bloom combinations.
- [ ] RenderDoc capture of Tidefront V0.10 confirms full-res `RGBA16F` targets reduced from 11 → 6 (~75 MB VRAM saved) and redundant HDR copy draws eliminated.

## Rollback Plan

Revert the PR commit(s). No asset format, C ABI, or scene schema changes are introduced.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Delta: None.
