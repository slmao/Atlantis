# Spec 0261 — Transparent & Additive FX Hardware GPU Instancing

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-21
- **Related Plan(s):** [Plan 0261](../plans/0261-transparent-and-additive-fx-hardware-instancing.md)
- **Approval:** slmao, 2026-12-21, joint Spec 0261 + Plan 0261 + ADR 0298 approval authorizing implementation through verification and PR
- **Related ADR(s):** [ADR 0298](../adr/0298-additive-alpha-mode-and-transparent-hardware-instancing.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Extend Atlantis's static-mesh hardware GPU instancing ([Spec 0247](0247-static-mesh-hardware-gpu-instancing.md) / [ADR 0288](../adr/0288-per-instance-vertex-stream-and-static-mesh-instancing.md)) to transparent visual-effects workloads by adding a first-class **`Additive`** blend/alpha mode (`rhi::ColorBlendMode::Additive`, `asset_system::MaterialAlphaMode::Additive`, `renderer::MaterialAlphaMode::Additive`), introducing a 3-phase deterministic draw order (`Opaque/Mask → Blend back-to-front → Additive state-sorted`) in `computeDrawOrder()`, and enabling contiguous hardware-instanced batching (`batchSize >= 2`) for both `Blend` and `Additive` static meshes across Forward main rendering and `drawBlends()` (`DeferredBlend`, `taa_blended_composite`, `dof_blended_composite`, `ssgi_diffuse_composition`) while reusing the existing 7 `instanced/*` vertex shaders with **zero** new shaders and **zero** cooked `.amat` schema-version bumps.

## Motivation / Problem Statement

[Spec 0247](0247-static-mesh-hardware-gpu-instancing.md) collapsed repeated opaque and alpha-tested static meshes by `>95%`, and [Spec 0249](0249-gpu-skeletal-skinning-and-instanced-crowd-animation.md) / Spec 0251 collapsed `10,000` GPU-skinned animated soldiers down to **14 main-pass draws and 4 shadow draws** on a live standalone C# game (`Tidefront`, Windows 11, Vulkan Deferred + CSM). However, as soon as combat VFX (`108` pooled transparent emissive meshes: muzzle flashes, projectile tracers, impact bursts, dust puffs, command pulses, artillery shells, and shield-break shockwaves across 7 materials) are active:

1. `SceneRenderPipeline::buildInstancedMaterialPipeline()` and `prepareInstancing()` unconditionally exclude `MaterialAlphaMode::Blend`, and both Forward `record()` and `drawBlends()` (`DeferredBlend` / TAA / DoF / SSGI) emit one individual `drawOne()` call per visible transparent entity.
2. Even if `Blend` items were instanced across contiguous runs, [ADR-0090](../adr/0090-transparency-blend-state-draw-order-and-depth-write.md)'s strict back-to-front camera-distance sort interleaves glowing combat VFX from different materials at overlapping world depths into dozens of length `1–3` runs.

Consequently, enabling just `108` VFX slots inflates `Tidefront 10K` main-pass draw calls from **14** to **55–77** (peak **90**) — `4×–6×` the draw count of the entire 10,000-unit animated army and harbor environment combined. Adding an order-independent commutative `Additive` alpha mode alongside transparent instancing collapses all `K` additive FX `(material, mesh)` pairs into **`K` single instanced draws** (regardless of camera angle or depth overlap) and coalesces contiguous `Blend` runs while keeping order-dependent alpha-blended glass/water/smoke strictly back-to-front and bit-for-bit compatible with existing goldens.

## Goals

- Add `rhi::ColorBlendMode::Additive` and its core Vulkan 1.0 blend attachment state (`src.rgb * src.a + dst.rgb`, destination alpha preserved, `depthWriteEnabled = false`, `cullMode = CullMode::None`).
- Add `MaterialAlphaMode::Additive` (`alpha_mode: additive`, binary field value `3`) across `Atlantis Asset System` (source, metadata, schema reflection, and 124-byte `.amat` encode/decode with zero schema-version bump), `Atlantis Renderer`, and `Atlantis Runtime` material realization.
- Extend `computeDrawOrder()` to a 3-phase deterministic ordering: non-transparent (`Opaque` then `Mask`) state-sorted, then `Blend` strictly back-to-front, then `Additive` stably state-sorted by `(pipelineRank, materialRank, meshRank)`.
- Enable static-mesh hardware instancing (`batchSize >= 2`) for both `Blend` and `Additive` materials in `SceneRenderPipeline::buildInstancedMaterialPipeline()` / `prepareInstancing()` and `Renderer::drawFrame()` (Forward `record()` and `drawBlends()`), reusing the existing `instanced/*` vertex shaders with **0** new `.slang` / `.spv` shaders.
- Preserve exact visual parity on `Blend` and `Additive` rendering, **0 B** extra instance VRAM / **0** extra pipelines on scenes with no repeated transparent meshes (e.g., Bistro unique glass), `VVL_HITS=0`, and passing Bistro golden + Release performance gates.

## Non-Goals

- New particle systems, GPU-computed particles, camera-facing billboard vertex shaders, soft depth-fade particles, or per-instance tint/opacity attributes (deferred to a dedicated future VFX/instancing spec).
- GPU-skinned transparent mesh instancing (`item.skinBuffer != nullptr` transparent draws remain excluded and stay on `drawOne()`).
- Planar reflection receivers (`planarReceiver` remains `MaterialAlphaMode::Blend`-only and excluded from instancing).
- Shadow casting, Deferred G-buffer writing, SSAO receiving, or Forward/Deferred SSGI opaque-pass participation for `Additive` materials (like `Blend`, `Additive` is transparent and renders only in the transparent pass).
- glTF 2.0 importer changes (glTF 2.0 defines only `OPAQUE`, `MASK`, and `BLEND`).
- Changes to C ABI (`atlantis_runtime_capi`), C# SDK APIs, `.ascene` scene grammar, or Linux build/CI support.

## Requirements

### Functional

- **R1 — RHI & Vulkan Backend `ColorBlendMode::Additive`:**
  - `rhi::ColorBlendMode` adds enumerator `Additive` after `PremultipliedAlpha`.
  - `VulkanDevice::createPipeline()` maps `ColorBlendMode::Additive` to:
    - `blendEnable = VK_TRUE`
    - `srcColorBlendFactor = VK_BLEND_FACTOR_SRC_ALPHA`, `dstColorBlendFactor = VK_BLEND_FACTOR_ONE`, `colorBlendOp = VK_BLEND_OP_ADD`
    - `srcAlphaBlendFactor = VK_BLEND_FACTOR_ZERO`, `dstAlphaBlendFactor = VK_BLEND_FACTOR_ONE`, `alphaBlendOp = VK_BLEND_OP_ADD`
  - Existing guard rejecting any non-`Disabled` `ColorBlendMode` on 3-HDR MRT pipelines (`vulkan_device.cpp`) automatically rejects `Additive` on MRT pipelines.

- **R2 — Asset System & Runtime `MaterialAlphaMode::Additive` (Binary-Compatible):**
  - `asset_system::MaterialAlphaMode` adds `Additive` (closed 4-enumerator vocabulary: `Opaque`, `Mask`, `Blend`, `Additive`).
  - Material source parser/serializer (`material_source.cpp`) accepts and emits `alpha_mode: additive` under the same PBR-only rule as `mask`/`blend` (`UnlitTextured`/`LitTextured` continue returning `AlphaModeNotSupportedForKind`; `metallic_roughness_map`/`occlusion_map` remain `Opaque`-only; `mirror_backface_normal` remains `Mask`-only).
  - Material metadata parser/serializer (`material_metadata.cpp`) and `asset_system_schema.cpp` reflection register `"additive"` / `MaterialAlphaMode::Additive`.
  - Cooked material artifact (`material_artifact.cpp`) encodes `Additive` as `uint32_t(3)` at existing byte offset `108` (`kMaterialArtifactHeaderSizeBytes = 124`, `schema_version = 9` unchanged), rejecting any value `>= 4` with `MaterialArtifactDecodeError::UnknownAlphaMode`. Existing cooked `0/1/2` `.amat` artifacts remain 100% byte-compatible.
  - `renderer::MaterialAlphaMode` adds `Additive` alongside helper `constexpr bool isTransparentAlphaMode(MaterialAlphaMode mode) noexcept` (`Blend || Additive`).
  - `runtime::alphaModeRealizationFor(MaterialAlphaMode::Additive)` returns:
    - `colorBlendMode = rhi::ColorBlendMode::Additive`
    - `depthWriteEnabled = false`
    - `cullMode = rhi::CullMode::None` (double-sided for FX cards/ribbons/shells)
    - `premultiplyDiffuseAlpha = false` (`constantId = 1` specialization constant omitted so the fragment shader outputs straight RGB+alpha and hardware evaluates `src.rgb * src.a + dst.rgb`)
    - `rendererAlphaMode = renderer::MaterialAlphaMode::Additive`
  - Every transparent-pass predicate across `Renderer` and `Runtime` (`deferred_frame.cpp`, `renderer.cpp`, `scene_render_pipeline.cpp`, `view_effects.cpp`, `deferred_opaque_probe.cpp`, `frame_capture.cpp`, `material_realization.cpp`) treats both `Blend` and `Additive` as transparent (no shadows, no Deferred G-buffer / `OpaqueRecords`, no SSAO, no opaque SSGI, activates `DeferredBlend` / TAA / DoF transparent continuation passes, and creates matching local-shadow receiver pipelines with `Additive` blend + `CullMode::None` + no `constantId=1`). Planar reflection receivers remain strictly `Blend`-only.

- **R3 — 3-Phase Deterministic Draw Order (`Opaque/Mask → Blend → Additive`):**
  - `renderer::DrawSortInput` adds trailing default `bool additive = false;` (preserving every existing caller unchanged).
  - `computeDrawOrder(items, cameraWorldPosition)` partitions visible items into three sequential phases:
    1. Non-transparent (`!blended && !additive`): stably state-sorted by `(alphaMasked, pipelineRank, materialRank, meshRank)` — identical to [ADR 0239](../adr/0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md).
    2. `Blend` (`blended && !additive`): stably sorted strictly back-to-front by squared distance from `cameraWorldPosition` — identical to [ADR-0090](../adr/0090-transparency-blend-state-draw-order-and-depth-write.md). Requires `cameraWorldPosition.has_value()`.
    3. `Additive` (`additive`): stably state-sorted by `(pipelineRank, materialRank, meshRank)` — deterministic, ASLR-independent, camera-independent batching of commutative linear HDR light additions.
  - `drawOrderFor()` in `renderer.cpp` populates `additive = true` plus `pipelineRank`, `materialRank`, and `meshRank` for `MaterialAlphaMode::Additive` items, and `blended = true` plus `worldSortPoint` for `MaterialAlphaMode::Blend` items.

- **R4 — Zero-New-Shader Transparent Instanced Pipelines & Orchestration:**
  - `SceneRenderPipeline::buildInstancedMaterialPipeline()` supports `MaterialAlphaMode::Blend` and `MaterialAlphaMode::Additive` for `InstancedPassVariant::Forward` and `InstancedPassVariant::ForwardLocalShadow` (rejecting MRT/AO/Deferred variants cleanly with `{}`):
    - Reuses the exact existing `instanced/*` vertex SPIR-Vs and canonical fragment SPIR-Vs (**0** new `.slang` or `.spv` files).
    - Configures `depthWriteEnabled = false`, `colorBlendMode` (`PremultipliedAlpha` for PBR `Blend`, `AlphaBlend` for `lit_textured` `Blend` under `ForwardLocalShadow`, `Additive` for `Additive`), `cullMode` (`CullMode::Back` for PBR `Blend`, `CullMode::None` for `Additive`), and fragment specialization `constantId = 1 -> 1U` for PBR `Blend` only (never `Additive`).
  - `SceneRenderPipeline::prepareInstancing()` admits static (`item.skinBuffer == nullptr`, `!(bindings.planar && item.planarReceiver)`) `Blend` and `Additive` items in `variantForMain`:
    - Transparent items ALWAYS resolve to `ForwardLocalShadow` (when `prepared.localShadow.has_value() && item.localShadowPipeline != nullptr`) or `Forward` — **even when `deferredActive == true`**, because `DeferredBlend` renders transparent items with Forward pipelines against the HDR target and read-only scene depth.
    - Existing O(N) zero-allocation Pass-1 repetition check guarantees **0 B** extra instance VRAM and **0** extra pipelines whenever no `(material, mesh, variant)` repeats `>= 2` times.
  - Shadow caster instancing continues excluding all transparent items (`Blend` and `Additive` cast no shadows).

- **R5 — Contiguous Transparent Batch Coalescing in `Renderer::drawFrame()`:**
  - Both Forward `record()` and `drawBlends()` (shared by `DeferredBlend`, `taa_blended_composite`, `dof_blended_composite`, and `ssgi_diffuse_composition`) coalesce contiguous runs of `>= 2` static transparent items (`Blend` or `Additive`) sharing `(instPipeline, material, mesh, localShadowPipeline)` and non-planar-receiver status into a single `drawInstancedBatch()` call via `writeInstanceMatrices()`.
  - Singleton transparent runs (`run.size() < 2`, e.g., an interleaved `Blend` item between two other materials), planar receivers, skinned transparent items, or items exceeding `maxInstances` fall back cleanly to `drawOne()` without consuming an instance slot or altering draw order.
  - `FrameDrawStats::mainPassDrawCalls` reflects the actual reduced GPU draw count while `FrameDrawStats::primaryDrawn` continues reporting total visible renderables.

- **R6 — Visual Parity, Validation Cleanliness & Performance Guarantees:**
  - Instanced `Blend` and `Additive` draws produce visually identical pixels to single-draw `drawOne()` (`maxChannelDiff <= 1` on RGBA8 tonemapped output) across Forward and Deferred paths, including non-uniform scales, overlapping additive bursts, and back-to-front `Blend` layering behind/before `Additive`.
  - All existing image regression goldens pass without regeneration; Bistro Release performance gate (`--gate --json`) remains clean with zero extra draws/binds/VRAM on unique-mesh transparent glass; Fatal Vulkan Validation Layers run clean (`VVL_HITS=0`).

### Non-functional

- **Performance:** On `Tidefront 10K` with `108` active VFX slots (`6` glowing additive materials + `1` alpha-blended dust material), main-pass draw calls drop from `55–77` (peak `90`) to **`~20–25`** (`<= 1` draw per active additive FX material/mesh pair), while scenes without repeated transparent meshes incur `0` extra draws, `0` extra pipeline builds, and `0 B` extra VRAM.
- **Memory:** Shares `SceneRenderView`'s existing growable `instanceBuffer` (`64 B` per batched transparent instance); adds `0` new shader artifacts on disk.
- **Portability (within the Vulkan-only Phase 1 constraint):** Core Vulkan 1.0 blend factors (`VK_BLEND_FACTOR_SRC_ALPHA`, `VK_BLEND_FACTOR_ONE`, `VK_BLEND_FACTOR_ZERO`) and per-instance vertex stream (`binding = 1`) supported identically on Windows and Android; zero Vulkan extensions; zero Linux additions.
- **Module Boundaries:** `Atlantis Asset System` remains `Core`-only; `Atlantis Renderer` remains `Core + RHI + RenderGraph`-only (`tests/renderer/module_boundary_tests.cpp`); `Atlantis RHI` exposes zero Vulkan types.

## Proposed Design

1. **RHI + Vulkan (`ColorBlendMode::Additive`):** Add `Additive` to `rhi::ColorBlendMode` (`src/rhi/include/atlantis/rhi/types.h`) and its explicit `case` in `VulkanDevice::createPipeline()` (`src/vulkan_backend/src/vulkan_device.cpp`).
2. **Asset System (`MaterialAlphaMode::Additive`):** Extend `asset_system::MaterialAlphaMode` (`material_types.h`), `asset_system_schema.cpp`, `material_source.cpp` (`alpha_mode: additive`), `material_metadata.cpp`, and `material_artifact.cpp` (field value `3` at offset `108`, preserving the 124-byte `schema_version = 9` binary format).
3. **Renderer Draw Order (`computeDrawOrder`):** Add `bool additive = false;` to `DrawSortInput` (`draw_order.h`) and collect `additive` indices in `draw_order.cpp`, stably state-sorting them by `(pipelineRank, materialRank, meshRank)` and appending them after the back-to-front `Blend` phase. Update `drawOrderFor()` in `renderer.cpp` to classify `Blend` vs `Additive`.
4. **Renderer & Runtime Transparency Classification + Realization:** Add `MaterialAlphaMode::Additive` and `isTransparentAlphaMode()` to `atlantis/renderer/material.h`, add `case Additive` to `alphaModeRealizationFor()` in `material_realization.cpp`, and update all transparent-pass checks in `deferred_frame.cpp`, `renderer.cpp`, `scene_render_pipeline.cpp`, `view_effects.cpp`, `deferred_opaque_probe.cpp`, `frame_capture.cpp`, and `material_realization.cpp`.
5. **Transparent Hardware Instancing (`view_effects.cpp` + `renderer.cpp`):**
   - Lift the transparent early-return in `buildInstancedMaterialPipeline()` for `Forward` / `ForwardLocalShadow`, matching `alphaModeRealizationFor()`'s blend mode, cull mode, `depthWriteEnabled = false`, and `constantId = 1` specialization constant (`Blend` PBR only).
   - Route static non-planar transparent items in `prepareInstancing()`'s `variantForMain` to `ForwardLocalShadow` / `Forward` regardless of `deferredActive`.
   - Enable contiguous `run.size() >= 2` coalescing via `drawInstancedBatch()` for transparent items in both Forward `record()` and `drawBlends()` (`DeferredBlend` / TAA / DoF / SSGI).

## Architectural Impact

Yes — this spec extends the backend-agnostic RHI blend enum (`rhi::ColorBlendMode`), the material alpha-mode vocabulary across `Asset System` / `Renderer` / `Runtime`, the deterministic 3-phase draw ordering contract (`computeDrawOrder()`), and the hardware instancing pipeline scope across Forward and Deferred transparent passes.

- **ADR:** [ADR 0298 — Additive Alpha Mode and Transparent Hardware GPU Instancing](../adr/0298-additive-alpha-mode-and-transparent-hardware-instancing.md) (`Proposed`; extends [ADR-0090](../adr/0090-transparency-blend-state-draw-order-and-depth-write.md), [ADR 0239](../adr/0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md), [ADR 0258](../adr/0258-physical-transparent-rendering-backface-culling-and-premultiplied-alpha.md), and [ADR 0288](../adr/0288-per-instance-vertex-stream-and-static-mesh-instancing.md)).

## Alternatives Considered

1. **Keep `Blend`-only and try to batch `Blend` without `Additive`:** Rejected because back-to-front sorting interleaves multi-material VFX at overlapping depths into length `1–3` runs, failing to collapse draw calls, and physically incorrect for glowing sparks/lasers/explosions whose alpha-over darkens overlapping light instead of summing HDR radiance.
2. **Disable sorting on `Blend` via a per-material flag (`unsorted_blend`):** Rejected because premultiplied alpha-over (`src + dst * (1 - srcA)`) is non-commutative — rendering it out of depth order produces visible popping/flickering when camera angles change. Commutative linear addition (`src.rgb * src.a + dst.rgb`) is mathematically order-independent.
3. **Introduce a separate particle/billboard subsystem or per-instance tint stream:** Rejected for this slice to stay strictly minimal, reuse all 7 existing `instanced/*` vertex shaders with zero new shaders, and avoid widening the instance vertex layout before an explicit particle/per-instance-payload spec is reviewed.
4. **Bump `.amat` `schema_version` (`9 → 10`):** Rejected because `alpha_mode` is already a dedicated 4-byte `uint32_t` enum field at offset `108` with unused enumerator value `3`; bumping `schema_version` would gratuitously invalidate every cooked Bistro and project material artifact on disk.

## Testing & Verification Plan

- **CPU Unit Tests (`R1–R5`):**
  - `tests/asset_system/` (`material_source_tests.cpp`, `material_metadata_tests.cpp`, `material_artifact_tests.cpp`, `asset_system_schema_tests.cpp`): round-trip `alpha_mode: additive`, binary field `3`, reject `>= 4` as `UnknownAlphaMode`, preserve `Opaque`-only/`Mask`-only/PBR-only guards.
  - `tests/runtime/material_realization_tests.cpp`: verify `alphaModeRealizationFor(Additive)` returns `ColorBlendMode::Additive`, `depthWriteEnabled = false`, `CullMode::None`, `premultiplyDiffuseAlpha = false`, `renderer::MaterialAlphaMode::Additive`.
  - `tests/renderer/draw_order_tests.cpp`: verify 3-phase ordering (`Opaque → Mask → Blend back-to-front → Additive state-sorted`), stability on ties, `Additive`-only without `cameraWorldPosition`, and recording-fake coalescing in both Forward `record()` and `DeferredBlend` (`drawBlends()`), including singleton `Blend` fallback to `drawOne()`.
  - `tests/renderer/module_boundary_tests.cpp` and `tests/renderer/scene_render_pipeline_tests.cpp`.
- **Headless Vulkan GPU Integration Tests (`R1, R4, R5, R6`):**
  - Extend `tests/vulkan_backend/instancing_gpu_tests.cpp`:
    - `Additive` blend-math commutativity check (overlapping additive quads sum radiance cleanly regardless of submission order; destination alpha preserved; double-sided `CullMode::None`).
    - Forward & Deferred (`DeferredBlend`) pixel parity (`maxChannelDiff <= 1`) between non-instanced and instanced `Blend` (contiguous runs) and `Additive` (interleaved across materials/depths collapsed to `K` draws), plus draw-call reduction verification and `0 B` lazy allocation when transparent meshes are unique.
    - Fatal Vulkan Validation Layers clean (`VVL_HITS=0`).
- **Image Regression & Performance Contract Gate (`R6`):**
  - Run `tests/image_regression/` (including `transparency_demo_gpu_tests`, `cutout_demo_gpu_tests`, `pbr_normal_map_demo_gpu_tests`, `shadow_gpu_tests`).
  - Run Release profiling Bistro gate (`--gate --applies` and `--gate --json`).
- **Downstream Real-World Validation (`Tidefront 10K`):**
  - Restage `atlantis-sdk-win-x64`, switch Tidefront's 6 glowing FX materials (`fx_muzzle`, `fx_tracer`, `fx_hit`, `fx_cmd`, `fx_shell`, `fx_breach`) to `alpha_mode: additive` (keeping `fx_dust` as `blend`), and verify `mainPassDraws` collapses from `55–77` to `~20–25` at `10K` with `GC=(0,0,0)` and `VVL_HITS=0`.

## Risks & Open Questions

- **Overlapping `Blend` + `Additive` depth ordering:** Because `Additive` draws run after `Blend` (both with `depthTestEnabled = true`, `depthWriteEnabled = false`), an additive spark strictly behind an opaque surface is properly occluded by the depth buffer, while an additive spark behind a semi-transparent `Blend` pane still adds its full energy rather than being attenuated by the pane's `(1 - srcA)`. This is standard in real-time engines (emissive/additive FX pass after alpha-blended geometry) and acceptable for Phase 1; refractive/attenuated transparent volume ordering is out of scope.
- **PBR lighting contribution on `Additive` materials:** Because `Additive` reuses the existing PBR fragment shaders with `srcColor = SRC_ALPHA`, authors control additive intensity cleanly through `emissive_factor` + `base_color_factor[3]` (alpha). Setting `base_color_factor = 0 0 0 A` with `emissive_factor = R G B` yields pure unlit HDR glow `emissive * A`, while non-zero albedo adds lit energy scaled by `A`.

## Out of Scope / Future Work

- Per-instance color/alpha/UV-rect payloads (`binding = 1` widening or SSBO) for smoothly fading particles without per-alpha materials.
- Soft depth-faded particles and camera-facing GPU billboards.
- GPU-skinned transparent mesh instancing.
