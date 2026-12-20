# ADR 0298: Additive Alpha Mode and Transparent Hardware GPU Instancing

- **Status:** Accepted
- **Date:** 2026-12-21
- **Deciders:** slmao
- **Acceptance:** Accepted by slmao (2026-12-21) under joint Spec 0261 + Plan 0261 + ADR 0298 review
- **Related Spec:** [Spec 0261](../specs/0261-transparent-and-additive-fx-hardware-instancing.md)
- **Extends:** [ADR-0090](0090-transparency-blend-state-draw-order-and-depth-write.md), [ADR 0239](0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md), [ADR 0258](0258-physical-transparent-rendering-backface-culling-and-premultiplied-alpha.md), [ADR 0288](0288-per-instance-vertex-stream-and-static-mesh-instancing.md)

Record one decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

[ADR 0288](0288-per-instance-vertex-stream-and-static-mesh-instancing.md) introduced core Vulkan 1.0 static-mesh hardware instancing (`binding = 1`, `VK_VERTEX_INPUT_RATE_INSTANCE`) and [Spec 0249](../specs/0249-gpu-skeletal-skinning-and-instanced-crowd-animation.md) added GPU-skinned crowd instancing, collapsing a 10,000-soldier real-time RTS scene (`Tidefront 10K`) down to `14` main-pass draws and `4` shadow draws. However, transparent VFX (`108` pooled glowing projectiles, muzzle flashes, impact bursts, artillery shells, shield-break shockwaves, and dust clouds across `7` materials) still trigger `41–76` individual uninstanced draws per frame because:

1. `SceneRenderPipeline::buildInstancedMaterialPipeline()` and `prepareInstancing()` exclude transparent materials, and neither Forward `record()` nor `drawBlends()` (`DeferredBlend` / TAA / DoF / SSGI) coalesces transparent items.
2. [ADR-0090](0090-transparency-blend-state-draw-order-and-depth-write.md) and [ADR 0258](0258-physical-transparent-rendering-backface-culling-and-premultiplied-alpha.md) only provide order-dependent premultiplied alpha-over (`MaterialAlphaMode::Blend`), which MUST be sorted strictly back-to-front by camera distance. Interleaved emissive VFX meshes at overlapping depths therefore break into dozens of length `1–3` runs even if contiguous `Blend` coalescing is enabled.

Meanwhile, Atlantis Phase 1 enforces strict constraints: core Vulkan 1.0 portability across Windows and Android, Render Graph as the sole submission path, shader-variant discipline (avoiding redundant shader binaries), binary compatibility with existing cooked assets where possible, and zero overhead on unique-mesh transparent scenes such as Bistro glass.

## Decision

1. **D1 — First-class `ColorBlendMode::Additive` and `MaterialAlphaMode::Additive` (binary-compatible `.amat`):**
   - Extend `rhi::ColorBlendMode` with `Additive`, realized in `VulkanDevice::createPipeline()` as `srcColor = VK_BLEND_FACTOR_SRC_ALPHA`, `dstColor = VK_BLEND_FACTOR_ONE`, `colorOp = ADD`, `srcAlpha = VK_BLEND_FACTOR_ZERO`, `dstAlpha = VK_BLEND_FACTOR_ONE`, `alphaOp = ADD` (commutative linear HDR light accumulation preserving destination alpha).
   - Extend `asset_system::MaterialAlphaMode` and `renderer::MaterialAlphaMode` with `Additive`, serialized as `alpha_mode: additive` in `.material.txt` and `.meta`, and encoded as `uint32_t(3)` at existing offset `108` of the 124-byte `schema_version = 9` `.amat` header (zero schema-version bump; values `>= 4` fail with `UnknownAlphaMode`).
   - Realize `Additive` in `runtime::alphaModeRealizationFor()` with `colorBlendMode = Additive`, `depthWriteEnabled = false`, `cullMode = CullMode::None` (double-sided for FX cards/shells/ribbons), and `premultiplyDiffuseAlpha = false` (`constantId = 1` omitted so hardware evaluates `src.rgb * src.a + dst.rgb`).
   - Treat both `Blend` and `Additive` as transparent via `renderer::isTransparentAlphaMode()` across shadow exclusion, Deferred G-buffer exclusion, SSAO/SSGI opaque-pass exclusion, and `DeferredBlend`/TAA/DoF transparent continuation passes, while keeping planar reflection receivers strictly `Blend`-only.

2. **D2 — 3-phase deterministic draw order (`Opaque/Mask → Blend back-to-front → Additive state-sorted`):**
   - Extend `DrawSortInput` with trailing default `bool additive = false;` and partition `computeDrawOrder()` into three ordered phases:
     1. Non-transparent (`Opaque` then `Mask`): stably state-sorted by `(alphaMasked, pipelineRank, materialRank, meshRank)` ([ADR 0239](0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md) unchanged).
     2. `Blend`: strictly back-to-front by squared distance from `cameraWorldPosition` ([ADR-0090](0090-transparency-blend-state-draw-order-and-depth-write.md) unchanged).
     3. `Additive`: stably state-sorted by `(pipelineRank, materialRank, meshRank)`, collapsing all visible instances of each `(pipeline, material, mesh)` pair into a single contiguous run regardless of camera angle or depth overlap.

3. **D3 — Zero-new-shader transparent instancing across Forward and `drawBlends()`:**
   - Reuse the existing `instanced/*` vertex SPIR-Vs and canonical fragment SPIR-Vs in `SceneRenderPipeline::buildInstancedMaterialPipeline()` for `Blend` and `Additive` under `InstancedPassVariant::Forward` and `InstancedPassVariant::ForwardLocalShadow` (**0** new `.slang` or `.spv` shaders).
   - In `SceneRenderPipeline::prepareInstancing()`, route static non-planar transparent items to `ForwardLocalShadow` or `Forward` even when `deferredActive == true`, matching the Forward pipelines consumed by `DeferredBlend`.
   - In `Renderer::drawFrame()`, enable contiguous `run.size() >= 2` batch coalescing via `drawInstancedBatch()` for both `Blend` (contiguous runs inside back-to-front order) and `Additive` (full material/mesh batches) in both Forward `record()` and `drawBlends()` (`DeferredBlend`, `taa_blended_composite`, `dof_blended_composite`, `ssgi_diffuse_composition`).

4. **D4 — Zero-overhead fallback for unique transparent meshes, interleaved `Blend` singletons, and planar receivers:**
   - Retain Pass-1 O(N) repetition detection (`count >= 2`) so scenes with unique transparent meshes (e.g., Bistro glass) allocate `0 B` extra instance memory and build `0` extra pipelines.
   - Any transparent run of length `1` (such as an interleaved `Blend` surface), planar receiver, skinned transparent mesh, or item exceeding `maxInstances` falls back cleanly to `drawOne()` without consuming an instance slot or altering draw order.

## Consequences

### Positive

- Collapses `N` additive FX entities across `K` `(material, mesh)` pairs to **`K` single GPU draw calls** in both Forward and Deferred paths regardless of camera angle or overlapping world depths, and coalesces contiguous `Blend` runs.
- Adds **0** new shaders, **0** `.amat` schema-version bumps (100% binary compatibility with Bistro and all existing cooked assets), **0** C ABI / C# SDK changes, and **0 B** / **0** extra pipelines on unique-mesh transparent scenes.
- Uses strictly core Vulkan 1.0 blend factors and `binding = 1` vertex instancing — portable across Windows and Android with zero extensions.

### Negative / Trade-offs

- Rendering `Additive` after `Blend` means an additive effect positioned behind a semi-transparent `Blend` pane is not attenuated by the pane's `(1 - srcA)` transmittance (though opaque geometry still depth-occludes it properly via `depthTestEnabled = true`). This is standard in real-time engines and acceptable for Phase 1.
- Interleaved `Blend` items from different materials at similar depths still fall back to single draws when back-to-front ordering breaks contiguity, preserving exact alpha-over visual correctness.
- Lazily creates one additional `VkPipeline` per actively instanced transparent `(Material*, InstancedPassVariant)` pair.

## Alternatives Considered

- **Batch `Blend` without adding `Additive`:** Rejected because back-to-front depth sorting fragments multi-material glowing VFX into length `1–3` runs and alpha-over darkens overlapping emissive bursts instead of summing HDR radiance.
- **Add an unsorted flag on `Blend`:** Rejected because premultiplied alpha-over is non-commutative and produces depth-order popping under camera motion; commutative linear addition is mathematically order-independent.
- **Bump `.amat` `schema_version` (`9 → 10`):** Rejected because offset `108` already stores `alpha_mode` as a `uint32_t` enum with enumerator `3` unassigned; bumping would unnecessarily break all existing cooked material artifacts.
- **Dedicated GPU billboard/particle pipeline with per-instance color stream:** Rejected for this slice to avoid introducing new shader permutations and widening `binding = 1` before a dedicated particle/per-instance-payload spec is reviewed.
