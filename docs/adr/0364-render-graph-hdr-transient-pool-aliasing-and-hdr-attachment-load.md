# ADR 0364: RenderGraph Physical HDR Transient Pool Aliasing and HdrColorTarget Load-In-Place

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-27 (Joint Human Review alongside Spec 0330 and Plan 0330)
- **Related Spec:** [Spec 0330](../specs/0330-render-graph-hdr-memory-aliasing-and-inplace-load.md)

## Context

`SceneRenderPipeline` currently allocates up to 11–14 independent full-resolution `RGBA16F` `HdrColorTarget` images (15.06 MB each at `1904×990`, 165–211 MB total), each with its own `vkAllocateMemory()` call. RenderDoc frame dissection of Tidefront V0.10 confirmed that GBuffer targets die after `DeferredResolve` and post-resolve HDR targets form a sequential chain whose true peak live count is only 4 transient images (+ 2 persistent TAA histories). Additionally, `render_graph::execute()` Guard 3 prohibits `AttachmentLoad::Load` on `HdrColorTarget`, forcing `projected_decals`, `DeferredBlend`, and `vfx_soft_particles` to emit redundant full-screen HDR copy draws.

## Decision

1. **Same-Image Transient Pool Aliasing (Not `VK_IMAGE_CREATE_ALIAS_BIT`):**
   - `CompiledGraph` computes deterministic per-resource `[firstPass, lastPass]` lifetimes and exposes greedy interval slot assignment (`assignTransientSlots()`).
   - `SceneRenderView` owns a small pool of full-resolution `RGBA16F` `HdrColorTarget` objects sized to the peak simultaneous transient demand (4 slots in Deferred, 2 in Forward). All single-frame full-res HDR logical resources (GBuffer + post-resolve chain) bind to pool slots assigned by `assignTransientSlots()`, reusing the **exact same `VkImage`** across disjoint lifetimes.
   - Persistent cross-frame targets (`taa_history[0..1]`) stay outside the transient pool.
2. **Physical HDR State Tracking & Aliasing Guards in `render_graph::execute()`:**
   - Mirror `physicalBufferState` with `physicalHdrState` (`const rhi::HdrColorTarget* → ResourceState`) so transitions are always emitted from the physical image's true prior layout/access state across aliased logical handles.
   - Enforce disjoint lifetimes (or valid sequential `AttachmentLoad::Load` handoff with no simultaneous `ShaderRead`) via `ATLANTIS_CHECK_MSG`.
3. **`AttachmentLoad::Load` on `HdrColorTarget` for In-Place Blending:**
   - Extend `rhi::CommandList::beginRendering()` overloads for `HdrColorTarget` with optional `AttachmentLoad colorLoad = AttachmentLoad::Clear` and widen RenderGraph Guard 3 to allow `AttachmentLoad::Load` on `hdrColorTarget` bindings.
   - Passes that only blend onto `postColor` without sampling it (`projected_decals`, `vfx_soft_particles`, and non-TAA `DeferredBlend`) declare an untagged ordering read on the prior logical resource and write the same physical `HdrColorTarget*` with `AttachmentLoad::Load`, emitting a `ColorAttachmentOutput → ColorAttachmentOutput` barrier and eliminating the redundant full-screen copy draw.

## Consequences

### Positive

- Cuts full-res HDR VRAM by 45–60% (75.3 MB saved in Tidefront V0.10; 120+ MB with SSGI/SpecGI/DoF) with zero visual difference.
- Preserves GPU lossless framebuffer compression (DCC/AFBC/UBWC) because the exact same `VkImage` is reused rather than aliasing overlapping `VkImage` descriptors on `VkDeviceMemory`.
- Eliminates 2–3 full-screen `RGBA16F` copy draws and 60–90 MB/frame of memory bandwidth while keeping RenderGraph's SSA single-producer declaration model intact.

### Negative / Trade-offs

- Does not alias heterogeneous extents/formats (e.g., Bloom mip chain vs full-res HDR); those smaller targets (~10 MB) remain separate allocations.
- In RenderDoc, multiple logical HDR passes share `transient_hdr_pool_0..3` resource names (still clearly distinguished by per-pass GPU debug scopes).

## Alternatives Considered

- **Vulkan `VkDeviceMemory` heap sub-allocator with `VK_IMAGE_CREATE_ALIAS_BIT`:** Rejected — significantly higher backend/allocator complexity and known to disable hardware DCC/UBWC/AFBC compression on several desktop/mobile Vulkan drivers for marginal (~10 MB) additional gain over same-format full-res pool aliasing.
- **Rewriting `RenderGraph` to allow multi-writer mutable resources (dropping SSA):** Rejected — weakens RenderGraph's core single-producer dependency derivation invariant (ADR-0017). Untagged ordering read + `AttachmentLoad::Load` achieves identical zero-copy execution without breaking SSA.
