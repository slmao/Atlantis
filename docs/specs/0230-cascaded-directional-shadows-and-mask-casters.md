# Spec 0230 — Cascaded Directional Shadows and Alpha-Tested (`Mask`) Shadow Casters

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0230](../plans/0230-cascaded-directional-shadows-and-mask-casters.md)
- **Approval:** Approved in PR #632 (`72443e14`)
- **Related ADR(s):** [ADR 0271](../adr/0271-cascaded-directional-shadow-atlas-and-alpha-tested-casters.md) (Accepted)

## Summary

Add opt-in 4-cascade camera-frustum-fitted directional shadows (`Light::shadowCascadeDistance`, scene source v26, cooked artifact v23, semantic version 15) rendered into a lazily allocated 2×2 `rhi::ShadowMap` atlas inside the existing `"shadow"` RenderGraph pass, paired with cascade-scaled normal/slope bias, tile-clamped PCF, smooth inter-cascade blending, and alpha-tested `MaterialAlphaMode::Mask` shadow casting (`shadow_cast/mask` shader). Scenes with default `shadowCascadeDistance == 0.0` keep the legacy single `1024×1024` world-anchored map and solid shadow pass **bit-identically** (`161/161` goldens untouched, including `cutout_demo`).

## Motivation / Problem Statement

Post-Spec-0228 (`9fbce5d0`, Bistro P5.28: 5-view MAE `10.7852`, Exterior `12.9804`, Interior `7.4924`), the largest remaining error across the entire Bistro Unity 6.3 HDRP benchmark is Atlantis's single origin-centered `1024×1024`, `32 m × 32 m × 29.9 m` directional shadow map (`ADR 0231` already noted this ceiling):

- **Out-of-bounds shadow truncation:** Unity HDRP Bistro uses a 4-cascade `4096×4096` atlas (`4 × 2048×2048`, `maxShadowDistance = 150 m`, split ratios `0.05 / 0.15 / 0.30 / 1.00`, `m_NormalBias = 0.1`, `m_SlopeBias = 0.5`). Atlantis leaves **14.5%** of `V02` and **15.0% XY + 4.0% Z** of `V03` outside its 32 m box (receiving unshadowed full sun — `24.7%` of `V03` error on the right arcade and far facade).
- **Solid-quad `Mask` shadow casters and coarse fixed bias:** `shadow_cast.slang` is position-only with no alpha test, so `Mask` ivy, hedges, and planters cast solid opaque card shadows onto sunlit stonework, while the `3.125 cm/texel` map and fixed `44.85 mm` NDC bias (`kShadowBias = 0.0015`) cause contact peter-panning and jagged edges.
- **Measured counterfactual ROI (full-res WITH CA on top of P5.28):** Strict binary shadow alignment saves `V01: −0.88`, `V02: −1.39`, `V03: −3.33` (`ExtAvg: −1.87`, `5V MAE: −1.12`), projecting **5-view MAE `10.79 → ~9.5–9.8` (breaking sub-10.0)**.

## Goals

- Add opt-in `Light::shadowCascadeDistance` (`0` = legacy off; `(0, 500]` m = 4-cascade camera-fitted CSM) across Asset System, World, Authoring, Connection/CLI, C++/C# SDKs, and Editor App.
- Render 4 texel-snapped, unjittered-camera-fitted ortho cascades into a lazily allocated 2×2 `rhi::ShadowMap` atlas (`4096×4096` desktop / `2048×2048` fallback & Android) in the existing `"shadow"` RenderGraph pass with **zero RHI or Vulkan Backend API changes**.
- Support alpha-tested `MaterialAlphaMode::Mask` shadow casting (`shadow_cast/mask`) on the cascade path without violating Vulkan per-descriptor-set immutability within a command buffer.
- Share the same CSM sampling (`directional_shadow.slang`) across Deferred, Forward PBR, Planar Reflections, and headless/diagnostic captures (`control.capture_directional_shadow_diagnostic`), staying strictly within Vulkan/Android's guaranteed 16 KB `maxUniformBufferRange`.
- Keep all default scenes (`shadowCascadeDistance == 0`) and `161/161` existing goldens (including `cutout_demo`, whose golden records a solid-plane shadow cast from the transparent corners of the `Mask` disc) **100% bit-identical**.

## Non-Goals

- Changing default `shadowCascadeDistance == 0` behavior, legacy `shadow_width=` / `shadow_depth_offset=`, or `cutout_demo` golden output.
- Authorable per-cascade split ratios, variable cascade counts other than 4, or PCSS / contact-hardening variable-penumbra filters.
- Hardware `depthClamp` or `VkImageView` 2D-array shadow textures (keeps zero new Vulkan features/RHI types).
- Alpha-tested shadow casting for local point shadows (`drawLocalShadow`).

## Requirements

### Functional

- **R1 (Authoring, schema, and persistence).** Add trailing `float shadowCascadeDistance = 0.0f;` to `Light` (`world::Light`, `asset_system::DecodedLight`, `asset_system::scene::Light`, generated C++/C# SDKs). Closed domain `[0.0f, 500.0f]`; Point lights must keep `0.0f` (`Constraint::DirectionalShadowCascadeDistance`).
  - Scene source **v26** (emitted only when `shadowCascadeDistance > 0.0f`): optional directional light suffix token `shadow_cascade_distance=<float>` after optional `shadow_pcf=1`, omitted when `0.0f`, canonical order, no duplicates, rejected on `v<=25` and point lights.
  - Cooked scene artifact **v23** (emitted only when `shadowCascadeDistance > 0.0f`): header extension bit `65536` (`1 << 16`, max flags `131071`), appending one LE `float` (`0.0f` for non-directional or lightless nodes) at the end of each v23 node record.
  - Advance `kSemanticVersion`, `kSceneSourceSemanticVersion`, `kSceneArtifactSemanticVersion` `14 → 15`; update `document_validation.cpp`, `SceneObjectPresets.cs`, `MainWindow.Inspector.cs`, and regenerate C++/C# bindings and `codec_vectors.jsonl`.
- **R2 (Cascade frustum math and texel snapping).** In `src/runtime/src/scene_extraction.{h,cpp}`, add pure helper `computeDirectionalShadowCascades(...)` using the **unjittered** active camera `(view, projection, nearZ, farZ)`, directional light travel direction, `shadowCascadeDistance`, and `tileSize`:
  - Effective max shadow distance `zMax = clamp(shadowCascadeDistance, nearZ + 0.5f, farZ)`.
  - Fixed 4-cascade HDRP split distances `s[c] = nearZ + (zMax - nearZ) * r[c]` with `r = {0.05, 0.15, 0.30, 1.00}`.
  - Exact closed-form minimal enclosing sphere `(center_c, radius_c)` per frustum slice `[n_c, f_c]` (rotation-invariant), light-space XY texel-snapped to `texelWorldSize = (2 * radius_c) / tileSize`.
  - Sunward caster pullback `pullback = max(100.0f, 2.0f * radius_c)` and rear extent `backExtent = radius_c + 16.0f` (`depthSpan = pullback + backExtent`), producing Vulkan `[0, 1]` Y-flipped ortho `cascadeViewProjection[4]`.
- **R3 (2×2 shadow atlas and alpha-tested `Mask` casters).**
  - Lazily allocate the 2×2 `rhi::ShadowMap` (`D32Sfloat`) only when `shadowCascadeDistance > 0.0f` (`4096×4096` / `tileSize = 2048` on desktop, fallback `2048×2048` / `tileSize = 1024` on allocation failure or `__ANDROID__`, fallback to legacy single map if both fail); release on scene reload when unused.
  - Render all 4 tiles inside the existing `"shadow"` RenderGraph pass via `cmd.setViewport(tile)` / `cmd.setScissor(tile)` with per-cascade frustum culling (skipping `Blend`).
  - Opaque casters reuse existing `local_shadow/cast` (`objectToClip` 64 B push constant, zero UBO).
  - Add one new shader `shadow_cast/mask` (`shaders/shadow_cast/shadow_cast_mask.slang`, `GROUPS core runtime android`, manifest `149 → 150`): `UNIFORM_STAGES none`, `SAMPLER_COUNT 1` (`binding(0, 0)` baseColor texture), 80 B push constants (`float4x4 objectToClip`, `float alphaCutoff`, `float baseColorAlpha`, `float2 _pad`), `CullMode::None`, `unlitTexturedVertexLayout`, discarding fragments where `baseColorTexture.Sample(uv).a * baseColorAlpha < alphaCutoff`.
  - Cache one `rhi::Pipeline` per distinct `(const rhi::SampledTexture*, const rhi::Sampler*)` pair in `SceneRenderView` (and capture scratch) so each `VkDescriptorSet` is written at most once per command buffer (Fatal VVL clean and `prepareIsolatedBindings` compatible). Untextured `Mask` materials skip if `baseColorAlpha < alphaCutoff`, else draw in the opaque batch.
- **R4 (Camera UBO and unified shading).**
  - Repurpose `FrameLightingData::_pad1` (offset 12, always 0 when off) as `std::uint32_t directionalShadowCascadeCount = 0;` (`0`/`1` = legacy, `4` = CSM).
  - Append `DirectionalShadowCascadeData` (320 B: `cascadeViewProjection[4]`, `splits`, `texelWorldSize`, `depthSpan`, `params`) after `ClusterLightData` at offset `13328` (`kCameraUniformBufferSizeBytes = 13648`; with `planarScreenToUv` = `13664 <= 16384` guaranteed Android limit).
  - Update `computeShadowFactor(float3 worldPosition, float3 surfaceNormal, float ndotl)` in `shaders/common/directional_shadow.slang` and its 5 call sites (`deferred_opaque_probe/resolve.slang` and the 4 `pbr_*.slang` shaders):
    - When `directionalShadowCascadeCount <= 1u`: execute the exact legacy single-map path (`kShadowBias = 0.0015`, `mapSize = 1024`).
    - When `directionalShadowCascadeCount > 1u`: select the first cascade `c ∈ {0..3}` enclosing the normal-biased point (`abs(ndc.xy) <= 0.995 && ndc.z in [0, 1]`, valid for main and planar reflection views alike), apply cascade-scaled normal offset `texelWorldSize * (0.75 + 1.25 * sinTheta)` + depth bias `texelWorldSize * (0.35 + 0.65 * sinTheta) / depthSpan`, sample with tile-clamped UV bounds (ADR 0245 4-tap bilinear PCF when `shadowPcf != 0`), blend smoothly across the outer 10% border (`edge > 0.90` or `ndc.z > 0.97`) into cascade `c + 1`, and fade smoothly to `1.0` across `[0.90 * zMax, zMax]`.
  - Wire CSM identically into `RuntimeApplication::runFrame()`, `frame_capture.cpp` (including `captureDirectionalShadowDiagnostic`), and `temporalContent` hash.

### Non-functional

- **UBO & VRAM Discipline:** `kCameraUniformBufferSizeBytes + 16 = 13664 <= 16384`; zero extra VRAM when `shadowCascadeDistance == 0`; lazy `64 MB` desktop / `16 MB` Android atlas only when opt-in CSM is active.
- **Manifest & Golden Stability:** `shader_manifest.json` `149 → 150` (`shadow_cast/mask`); `161/161` existing image-regression goldens pass with **zero golden refresh**.
- **Portability:** Zero new Vulkan features (`depthClamp` not required); compiles cleanly on Windows and Android.

## Architectural Impact

- **Modules touched:** `Atlantis Asset System` (v26/v23 schema & semantic v15), `Atlantis World` (`Light::shadowCascadeDistance`), `Atlantis Authoring` (validation), `Atlantis Shaders` (`shadow_cast/mask` + `directional_shadow.slang` + 5 PBR/Deferred UBO headers), `Atlantis Renderer` (`DirectionalShadowCascadeInput`, lazy cascade atlas & per-texture Mask pipeline cache, `"shadow"` pass execution), `Atlantis Runtime` (cascade math, UBO tail, live & capture wiring), generated `C++/C# SDK` bindings, and `Atlantis Editor App` inspector/presets.
- **ADR:** Recorded in [ADR 0271](../adr/0271-cascaded-directional-shadow-atlas-and-alpha-tested-casters.md) (supersedes [ADR 0231](../adr/0231-authored-directional-shadow-coverage.md) only for opt-in cascaded lights; preserves ADR 0231 and [ADR 0245](../adr/0245-directional-shadow-pcf.md) on default lights).
- **Unchanged:** `Atlantis RHI`, `Atlantis Vulkan Backend`, `Atlantis RenderGraph`, `Atlantis Platform`, `Atlantis Remote` wire verbs, `Atlantis MCP`.

## Alternatives Considered

- **Enable alpha-tested `Mask` shadow discard unconditionally on legacy `shadowCascadeDistance == 0`:** Rejected — mathematical ray-check on `cutout_demo.scene.txt` proves node 1's transparent plane corners cast a solid shadow onto node 2's sphere in the committed golden (`cutout_demo_512x512_rgba8unorm.png`), which would force a golden refresh and violate ADR 0042 baseline stability.
- **Single shared `shadowCastMaskPipeline_` re-binding textures between draws:** Rejected — Atlantis binds one `VkDescriptorSet` per `Pipeline`; mutating it between draws in the same command buffer triggers Fatal VVL (`vkUpdateDescriptorSets` after bind). Per-`(texture, sampler)` cached pipelines avoid all RHI/Vulkan Backend changes.
- **`VkImageView` 2D texture array (`Texture2DArray`) for cascades:** Rejected — requires new RHI `ShadowMap` array APIs and shader binding changes, whereas a 2×2 2D atlas reuses existing `rhi::ShadowMap`, `setViewport`/`setScissor`, and `local_shadow`'s proven precedent cleanly.

## Testing & Verification Plan

- **Asset/World/Authoring/SDK tests (R1):** Round-trip source v26 and cooked artifact v23 tests (canonical order, omission when `0`, point-light rejection, `v<=25` rejection, out-of-range rejection), updated schema/fingerprint/generated C# & C++ SDK conformance tests.
- **Cascade math unit tests (R2):** Pure unit tests in `tests/runtime/scene_extraction_tests.cpp` verifying split monotonicity, bounding-sphere containment of all 8 frustum corners per slice, texel-snap stability under camera translation, rotation-invariant cascade radius, pullback span, and `kCameraUniformBufferSizeBytes == 13648 <= 16384`.
- **Real-GPU CSM & `Mask` shadow tests (R3, R4):** `[spec0230]` GPU tests in `tests/runtime/runtime_smoke_gpu_tests.cpp` (and/or `shadow_gpu_tests.cpp`) under Fatal VVL verifying:
  1. Distant receiver beyond 32 m (e.g., 60 m from origin) is unshadowed at `shadowCascadeDistance == 0` and shadowed with `shadowCascadeDistance = 150`.
  2. Alpha-tested `Mask` caster casts shadow through opaque texels and lets sunlight pass through discarded transparent texels (with multiple distinct `Mask` textures in one frame under Fatal VVL).
  3. Inter-cascade coverage and `captureDirectionalShadowDiagnostic` succeed cleanly.
- **Full Regression & Gates:** Full non-GPU + GPU CTest suites, `161/161` image regressions (**zero golden refresh**), `--gate --applies` + formal perf gate (verdict/exit reported honestly), and Bistro P5.29 5-view live verification (`shadow_cascade_distance=150` on exterior `01`–`03`, unchanged interior `04`–`05`, target **5V MAE `< 10.0`**).
