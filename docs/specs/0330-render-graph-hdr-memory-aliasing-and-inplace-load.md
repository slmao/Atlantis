# Spec 0330: RenderGraph Transient HDR Memory Aliasing and Load-In-Place Post-Processing

- **Status:** Approved
- **Author:** slmao (drafted with Antigravity)
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0330](../plans/0330-render-graph-hdr-memory-aliasing-and-inplace-load.md)
- **Approval:** slmao, 2026-12-27 (Joint Human Review approving Spec 0330, ADR 0364, and Plan 0330 for implementation)
- **Related ADR(s):** [ADR 0364](../adr/0364-render-graph-hdr-transient-pool-aliasing-and-hdr-attachment-load.md) (`Accepted`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md). State each requirement once; link ADR rationale and map verification directly to requirements.

## Summary

Adds compiled resource lifetime analysis, physical `HdrColorTarget` aliasing validation/state tracking, and `AttachmentLoad::Load` support for `HdrColorTarget` to `Atlantis RenderGraph` / `RHI` / `Vulkan Backend`, then upgrades `SceneRenderPipeline` and `Renderer` to: (1) alias all single-frame full-resolution `RGBA16F` HDR targets (including dead GBuffer targets after `DeferredResolve`/`SpecularGI` compose) onto a minimal RenderGraph-colored physical transient pool, and (2) eliminate redundant full-screen HDR copy draws on additive/alpha-blended post passes that do not sample their predecessor HDR color (`projected_decals`, `vfx_soft_particles`, and non-TAA `DeferredBlend`).

## Motivation / Problem Statement

Live RenderDoc dissection of Tidefront V0.10 (`1904×990`, Deferred + TAA + Decals + Water + VFX + Bloom) measured **176.44 MB** in `ColorRenderTargets`, dominated by **11 dedicated full-resolution `1904×990 R16G16B16A16_FLOAT` images (15.06 MB each = 165.66 MB)**:
- `opaque_surface`, `opaque_shading`, `opaque_payload` (3 × 15.06 MB) — completely dead after `DeferredResolve` (or `SpecularGI` compose).
- `hdr_color`, `projected_decal_hdr`, `water_surface_hdr`, `deferred_blend_hdr`, `vfx_soft_hdr_target`, `bloom_composite` (6 × 15.06 MB) — strictly sequential ping-pong chain where at most 2 are live simultaneously.
- `taa_history[0..1]` (2 × 15.06 MB) — persistent cross-frame history (must remain unaliased).
- When SSGI, SpecularGI, and DoF are also enabled, up to **14 dedicated full-res HDR targets (211 MB)** exist simultaneously.
- Furthermore, `projected_decals`, `DeferredBlend`, and `vfx_soft_particles` each issue an extra full-screen 15 MB copy draw (`ShaderRead` → `ColorAttachmentOutput`) solely because `render_graph::execute()` Guard 3 (`execution.cpp:210`) restricts `AttachmentLoad::Load` to `RenderTarget`/`Texture` and forbids binding the same physical `HdrColorTarget*` to sequential logical resources.

## Goals

- Add deterministic resource lifetime ranges (`firstPass`, `lastPass`) and greedy interval slot coloring to `CompiledGraph` (`Atlantis RenderGraph`).
- Support safe physical `HdrColorTarget*` aliasing across disjoint-lifetime logical resources in `render_graph::execute()` with physical-resource state tracking (`physicalHdrState`) and exact Vulkan barriers (`VVL = 0`).
- Support `AttachmentLoad::Load` on `HdrColorTarget` in `RHI`, `Vulkan Backend`, and `RenderGraph` for in-place blending passes without read-write feedback hazards.
- Replace dedicated per-feature full-res transient `HdrColorTarget` allocations in `SceneRenderPipeline` with a shared RenderGraph-driven transient HDR pool (cutting Tidefront full-res HDR images from 11 → 6, saving **75.3 MB VRAM**; up to **120+ MB** with SSGI/SpecGI/DoF).
- Eliminate redundant full-screen HDR copy draws in `projected_decals`, `vfx_soft_particles`, and non-TAA `DeferredBlend` while strictly protecting persistent `taa_history` targets from in-place mutation.
- Preserve **pixel-identical rendering** across all existing Forward, Deferred, TAA, GI, Water, Decal, VFX, DoF, and Bloom regression tests and goldens.

## Non-Goals

- Raw `VkDeviceMemory` sub-allocation / `VK_IMAGE_CREATE_ALIAS_BIT` aliasing across heterogeneous formats or resolutions (e.g., aliasing half-res Bloom mips with full-res HDR; see [ADR 0364](../adr/0364-render-graph-hdr-transient-pool-aliasing-and-hdr-attachment-load.md) Alternatives Considered).
- Changing GBuffer attachment format (`RGBA16F` → `RGBA8`/`RGB10A2`) — separate rendering/shader spec.
- Modifying `water_surfaces` copy/input contract (`water_surfaces` samples scene HDR for refraction/SSR, so it reads Slot A and writes Slot B cleanly via the transient pool with zero extra VRAM).
- Changing RenderGraph's SSA single-producer declaration model (`RenderGraphBuilder::writes()` remains one producer per logical `ResourceHandle`).

## Requirements

### Functional

- **R1 — `CompiledGraph` Lifetime Analysis & Transient Slot Assignment (`Atlantis RenderGraph`).**
  - Add `struct CompiledResourceLifetime { std::size_t firstPass; std::size_t lastPass; bool used; }` and `CompiledGraph::resourceLifetime(CompiledResourceId) const` computed deterministically during `compile()` over compiled pass order.
  - Add a pure helper `assignTransientSlots(const CompiledGraph&, std::span<const CompiledResourceId> candidates) -> std::vector<std::size_t>` (deterministic greedy interval coloring by `(firstPass, resource.index())`, assigning the lowest free slot whose previous occupant satisfies `prev.lastPass < curr.firstPass`, or `prev.lastPass == curr.firstPass` only when explicitly marked non-conflicting).
- **R2 — `RenderGraph` Physical `HdrColorTarget` Aliasing & State Tracking (`Atlantis RenderGraph`).**
  - Track per-physical-pointer state (`std::unordered_map<const rhi::HdrColorTarget*, rhi::ResourceState> physicalHdrState`) inside `render_graph::execute()`, mirroring the existing `physicalBufferState` mechanism (`execution.cpp:222`).
  - Validate via `ATLANTIS_CHECK_MSG` that whenever two distinct logical `ResourceBinding` entries reference the same `rhi::HdrColorTarget*`:
    - **Disjoint aliasing (`AttachmentLoad::Clear`):** the earlier logical resource's `lastPass` is strictly before the later resource's first write pass (`prev.lastPass < next.firstPass`), and no pass simultaneously reads and writes the same physical `HdrColorTarget*`. On transitioning into the later logical resource's first write, transition from `physicalHdrState[ptr]` → `ColorAttachmentOutput` (discarding prior contents via `VK_ATTACHMENT_LOAD_OP_CLEAR` after full prior-reader synchronization).
    - **In-place load (`AttachmentLoad::Load`):** the later logical resource's first pass writes it with `AttachmentLoad::Load`, reads no `ShaderRead`/`ComputeShaderSampledRead` of the same physical `HdrColorTarget*` in that pass, and its `incomingState` (or `physicalHdrState[ptr]` from an earlier pass in the same graph) is non-`Undefined`. Emit a `ColorAttachmentOutput → ColorAttachmentOutput` (or prior-state → `ColorAttachmentOutput`) barrier preserving contents and begin rendering with `AttachmentLoad::Load`.
  - Widen Guard 3 (`execution.cpp:210`) to permit `AttachmentLoad::Load` on `hdrColorTarget` bindings under the rules above (both cross-`execute()` with non-`Undefined` `incomingState` and intra-graph sequential handoff from a prior pass writing the same physical `HdrColorTarget*`).
- **R3 — RHI & Vulkan Backend `HdrColorTarget` Load Support (`Atlantis RHI`, `Atlantis Vulkan Backend`).**
  - Extend `CommandList::beginRendering(HdrColorTarget&, ClearColorValue, AttachmentLoad colorLoad = AttachmentLoad::Clear)` and the `HdrColorTarget + Texture(depth)` overload with optional `AttachmentLoad colorLoad = AttachmentLoad::Clear` (defaulting to `Clear` so every existing caller compiles unchanged).
  - In `VulkanCommandList`, map `colorLoad` to `VK_ATTACHMENT_LOAD_OP_LOAD` vs `VK_ATTACHMENT_LOAD_OP_CLEAR` (`vulkan_command_list.cpp:399`) and ensure `transitionResource(HdrColorTarget&, ColorAttachmentOutput, ColorAttachmentOutput)` emits a valid `COLOR_ATTACHMENT_OUTPUT` write-to-read/write barrier (`VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT → VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT`) when transitioning an in-place loaded HDR attachment between sequential draw passes.
- **R4 — `SceneRenderPipeline` Transient HDR Pool (`Atlantis Renderer`).**
  - Add a view-scoped full-resolution `RGBA16F` transient HDR pool (`TransientHdrPool`, owning `std::vector<std::unique_ptr<rhi::HdrColorTarget>>`, allocated on demand up to peak chromatic demand — 4 slots in standard Deferred, 2 slots in Forward) to `SceneRenderView`, accounted cleanly under existing `AllocationLimit` budgets.
  - Eliminate dedicated per-feature full-res transient `HdrColorTarget` members for: `hdr_color`, `opaque_surface`, `opaque_shading`, `opaque_payload`, `projected_decal_hdr`, `water_surface_hdr`, `deferred_blend_hdr`, `vfx_soft_hdr_target`, `bloom_composite`, `dof_hdr`, `deferred_ssgi_composition`, `specular_gi_composition`, and `blendContinuation` — binding all active single-frame full-res HDR logical resources in `Renderer::drawFrame()` from the transient pool via `assignTransientSlots()`.
  - **Persistent history safety:** `taa_history[0..1]` (and planar reflection / half-res SSGI history / Bloom mip pyramid targets) remain dedicated persistent allocations outside the full-res transient pool so cross-frame TAA history is never overwritten or aliased.
- **R5 — Load-In-Place Copy Elimination (`Atlantis Renderer`).**
  - When a pass only alpha-blends onto `postColor` without sampling it AND `postColor` is a mutable transient target (NOT `taa_history[curr]`):
    - `projected_decals` blends in-place onto `postColor` with `AttachmentLoad::Load` (0 copy draws).
    - `vfx_soft_particles` blends in-place onto `postColor` with `AttachmentLoad::Load` (0 copy draws; whenever `DeferredBlend` produced a transient target, or when TAA is off).
    - `DeferredBlend` / `blendContinuation` blends in-place with `AttachmentLoad::Load` when `postColor` is transient (TAA off); when `postColor` is `taa_history[curr]` (TAA on), it keeps the 1 copy draw into an aliased transient pool slot (0 extra VRAM, TAA history preserved intact).
  - `water_surfaces` samples `postColor` for refraction/SSR, so it always reads Slot A and writes an aliased Slot B (0 extra VRAM, no read-write hazard).

### Non-functional

- **Performance:** Eliminates 2–3 full-screen `1904×990 RGBA16F` read+write copy draws per frame (saving ~60–90 MB/frame memory bandwidth and 2–3 draw calls/barriers) with zero hardware framebuffer compression (DCC/AFBC/UBWC) penalty.
- **Memory:** Reduces Tidefront V0.10 full-resolution HDR targets from **11 images (165.66 MB) → 6 images (90.36 MB)** (4 transient pool + 2 TAA history = **75.3 MB saved**, -45.5%); saves **120+ MB** when SSGI + SpecularGI + DoF are active.
- **Determinism & Parity:** All existing image regression goldens (Forward, Deferred, AO, TAA, GI, Water, Decals, VFX, DoF, Bloom) remain bit-identical or within existing golden tolerances with `VVL = 0`.

## Proposed Design

1. **Lifetime & Coloring (`render_graph`):** `CompiledGraph::compile()` records `[firstPass, lastPass]` per logical resource in one O(P + U) pass. `assignTransientSlots()` sorts candidate resources by `(firstPass, id)` and greedily assigns physical slot indices.
2. **In-Place Handoff in `Renderer::drawFrame()`:** For an in-place pass (e.g., `projected_decals` after `DeferredResolve`), the builder declares `decalPass` reading `postResource` as an **untagged ordering dependency** (`builder.reads(decalPass, postResource)` — preserving SSA ordering without requesting `ShaderRead`!) and writing `decalHdr` as `ColorAttachmentOutput`; in `bindings`, `decalHdr` binds the exact same `HdrColorTarget*` with `load = AttachmentLoad::Load`. `execute()` sees the same physical `HdrColorTarget*` already in `ColorAttachmentOutput`, emits the intra-attachment barrier, and opens dynamic rendering with `VK_ATTACHMENT_LOAD_OP_LOAD`.
3. **Aliasing Dead GBuffer Targets:** Because `opaque_surface`, `opaque_shading`, and `opaque_payload` have `lastPass <= specComposePass` (or `DeferredResolve`), `assignTransientSlots()` automatically reuses their 3 physical `HdrColorTarget*` slots for `projected_decal_hdr`, `water_surface_hdr`, `deferred_blend_hdr`, `vfx_soft_hdr`, and `bloom_composite` — requiring at most **4 physical transient slots total** across the entire Deferred pipeline!

## Architectural Impact

Yes — extends `CompiledGraph` public API (`resourceLifetime()`, `assignTransientSlots()`), `render_graph::execute()` physical HDR aliasing and `AttachmentLoad::Load` semantics, and `rhi::CommandList::beginRendering()` overloads for `HdrColorTarget`. Recorded in [ADR 0364](../adr/0364-render-graph-hdr-transient-pool-aliasing-and-hdr-attachment-load.md).

## Alternatives Considered

- **Vulkan raw `VkDeviceMemory` heap aliasing (`VK_IMAGE_CREATE_ALIAS_BIT`):** Rejected for Phase 1 — increases allocator complexity and disables GPU lossless framebuffer compression (DCC/UBWC/AFBC) on several desktop/mobile drivers, whereas all full-res HDR targets share identical `Extent2D`, `VkFormat`, and `VkImageUsageFlags` and can reuse the exact same `VkImage` object directly with zero compression penalty.
- **In-place `DeferredBlend` onto `taa_history[curr]`:** Rejected — mutating `taa_history[curr]` with post-TAA transparent geometry corrupts next frame's TAA temporal reprojection.

## Testing & Verification Plan

- **Unit tests (`tests/render_graph/`):** Lifetime calculation tests (linear chains, fan-out readers, unused resources), `assignTransientSlots()` chromatic optimality tests (4-slot GBuffer + post chain), physical HDR aliasing valid/invalid guard tests (overlapping lifetime rejected, same-pass read+write rejected, intra-graph `AttachmentLoad::Load` barrier recorded).
- **Unit & GPU tests (`tests/vulkan_backend/`, `tests/renderer/`):** `HdrColorTarget` `AttachmentLoad::Load` preservation GPU test (Pass 1 clears+draws red, Pass 2 loads+blends green without copy, readback matches exact blend); transient pool aliasing multi-pass GPU test with **Vulkan Validation Layers clean (`0` errors, including VVL Synchronization Validation if enabled)**.
- **Regression & Golden Suite:** Full `tests/renderer/` & `tests/image_regression/` goldens (Forward, Deferred, TAA, ProbeHybrid GI, SSGI, SpecularGI, Water, Decals, VFX Soft Particles, DoF, Bloom) pass unchanged.
- **RenderDoc Verification (Tidefront V0.10):** Capture frame on `cam=10`, verify `ColorRenderTargets` full-res HDR count drops from 11 → 6 (saving ~75 MB) and `Projected decals HDR copy` + `VFX soft HDR copy` draws disappear completely.

## Risks & Open Questions

- **Sync hazards on aliased `VkImage` reuse:** Mitigated by `physicalHdrState` tracking in `render_graph::execute()` (always transitioning from the actual prior physical state — e.g., `ShaderRead` or `ComputeShaderSampledRead` — into `ColorAttachmentOutput` before `LOAD_OP_CLEAR`) plus VVL verification.
- **Debug names in RenderDoc:** Aliased pool slots get clear diagnostic names (`transient_hdr_pool_0..3`); individual RenderGraph pass debug scopes (`ATL_PROFILE_GPU_SCOPE`) continue naming each logical stage clearly.

## Out of Scope / Future Work

- Cross-resolution/cross-format `VkDeviceMemory` heap aliasing (Bloom pyramid, half-res AO/GI targets).
- GBuffer format compression (`RGBA16F` → `RGBA8`/`RGB10A2` packing) — independent follow-up spec.
