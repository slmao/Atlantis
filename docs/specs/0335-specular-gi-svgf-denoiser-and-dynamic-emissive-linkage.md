# Spec 0335: Specular GI Variance-Guided SVGF Denoiser & Dynamic Light/Emissive Linkage (Wave 14A)

- **Status:** Approved
- **Author:** AI Agent
- **Approved:** 2026-12-27 (joint Spec 0335 + ADR 0369 + Plan 0335 review)
- **Target Phase:** Phase 1
- **Architectural Impact:** Yes — [ADR 0369](../adr/0369-specular-gi-lds-pair-packed-variance-and-two-pass-atrous.md)
- **Prerequisite:** [Spec 0309](0309-hybrid-specular-gi.md), [Spec 0332](0332-deferred-motion-vectors-and-temporal-gi.md)

## Problem Statement

1. **Mid-roughness glossy flicker & camera-pan swimming (`roughness 0.16–0.55`):** `specular_gi_trace.comp.slang` fetches a single nearest half-res history texel without tracking luminance variance, and `specular_gi_filter.comp.slang` runs one fixed-radius pass. Wide GGX VNDF cones on brushed metal, satin wood, and wet stone exhibit residual firefly shimmer and sub-texel swimming under motion, while low-variance sharp highlights risk over-blurring.
2. **Sluggish specular & GI response to continuous dynamic lights and emissive edits:** `SpecularGiResources::applyLightingChange()` ignores `DiffuseGiLightingChange::Continuous`, leaving moving/pulsing local lights with 10–30 frame reflection trails. Runtime emissive surface-cache refreshes (`uploadedRevision` updates on static geometry) do not trigger fast specular/surfel convergence. `light_surfaces.comp.slang` also computes `length()` before range rejection on up to 64 local lights.

## Goals

- Eliminate mid-roughness (`0.16–0.55`) specular shimmer via Welford EMA temporal variance (`16-bit/half-texel`), 2×2 bilinear disocclusion-aware history reprojection, and a 2-pass variance-guided A-Trous filter.
- Keep 1080p Specular GI strictly inside the existing `kDeferredSpecularGiBudget` (`30 MiB`), with **0 new compute shaders** and pure Vulkan 1.0 `OpCapability Shader` (no `VK_KHR_16bit_storage`).
- Deliver instant (`<= 6` frames) specular and surfel convergence on `Continuous` local-light motion and runtime emissive surface-cache updates, plus squared-distance early-out in `light_surfaces.comp.slang`.

## Non-Goals

- Changing G-buffer MRT layout (`3×RGBA16F`), `PbrPushConstants`, Forward path, C ABI, C# SDK, Editor UI, or Android shader manifest (`65/0`).
- Adding ray-traced reflections (`VK_KHR_ray_query`) or changing `kDeferredSpecularGiBudget`.
- Foliage/VFX/Volumetric Fog GI (deferred to Wave 14B) or GI Quality Tiers (Wave 14C).

## Requirements

- **R1 — Pair-Packed Welford Variance & Bilinear History Reprojection:**
  - `SpecularGiResources` allocates ping-pong half-res variance buffers `varianceBuffers[0..1]` (`ceil(halfW/2) * halfH * 4` bytes = `0.989 MiB` each @ 1080p, `1.978 MiB` total; full 1080p Specular GI `29.68 MiB <= 30 MiB`).
  - `specular_gi_trace.comp.slang` (bindings `17` prev variance, `18` curr variance; within `kMaxComputeBindings = 20`) performs 2×2 bilinear disocclusion-aware fetch from `prevSpecHistory` + `prevVarianceBuf`, updates Welford EMA luminance variance `var = lerp(prevVar, diff*diff, alphaVar)` (zero fp16 catastrophic cancellation), and writes pair-packed `half2(varEven, varOdd)` via 8×8 LDS barrier with zero atomics and zero races.
- **R2 — 2-Pass Variance-Guided SVGF A-Trous Filter (`0` New Shaders):**
  - `specular_gi_filter.comp.slang` accepts a `16 B` push constant `SpecularFilterPush { uint stepSize; uint passIndex; uint flags; uint pad; }` and bindings `5` (`inVarianceBuf`) + `6` (`outVarianceBuf`).
  - **Pass 0 (`stepSize=1`, `passIndex=0`):** reads `currSpec` + `currVar` -> writes `prevSpec` (dead after `specular_gi_trace`) + `prevVar` (3×3 filtered variance). Uses 3×3 spatial variance fallback when `age < 4`, luminance edge-stopping `exp(-|L_i - L_c| / (phiL * sqrt(var) + eps))`, plus depth/normal/roughness weights.
  - **Pass 1 (`stepSize=2`, `passIndex=1`):** reads `prevSpec` + `prevVar` -> writes `filteredSpec`. Smooth mirrors (`roughness < 0.14`) and already-converged low-variance texels (`age >= 8 && relStd < 0.08`) fast-copy without neighbor taps; rough-glossy high-variance texels run stride-2 variance-guided A-Trous. When `prevSpec == nullptr`, falls back cleanly to 1-pass `currSpec -> filteredSpec`.
- **R3 — Continuous Dynamic Light & Emissive Surface-Cache Linkage:**
  - `SpecularGiResources::applyLightingChange()` handles `DiffuseGiLightingChange::Continuous` with a 6-frame hold (`dynamicLightingFramesLeft = 6`), setting `kSpecFlagDynamicLighting = 1u << 7u` to boost temporal `minAlpha >= 0.24` and cap `maxAge = 10` for lag-free specular tracking without hard history resets.
  - Emissive/material surface-cache revisions (`uploadedRevision` increment on the same `sceneGeneration`) trigger `Continuous` dynamic lighting pulse on both `ProbeWorldGiResources` and `SpecularGiResources`.
  - `light_surfaces.comp.slang` rejects out-of-range point/spot lights via `dot(toLight, toLight) >= range * range` before `sqrt` and skips zero-attenuation spot cones before shadow fetches.
- **R4 — Parity, Purity & Performance Gate:**
  - `168/168` golden regressions unchanged; Windows Debug Fatal-VVL `0` errors; Android `arm64-v8a` Clang `-Werror` clean; SPIR-V 1.0 `OpCapability Shader` pure; Bistro `1920×1080` `ProbeSurfel + SpecHybrid` `gpu_span p50` delta `<= +0.15 ms` (target `<= +0.05 ms` via mirror/low-variance Pass-1 early-out).

## Proposed Design

See [ADR 0369](../adr/0369-specular-gi-lds-pair-packed-variance-and-two-pass-atrous.md) for the exact memory layout, LDS pair-packing invariant, and dead-`prevSpec` ping-pong contract.

## Architectural Impact

- Touches `Atlantis Renderer` (`diffuse_gi.h`, `specular_gi.cpp`, `renderer.cpp`, `scene_render_pipeline.cpp`) and compute shaders (`specular_gi_common.slang`, `specular_gi_trace.comp.slang`, `specular_gi_filter.comp.slang`, `light_surfaces.comp.slang`, `shaders/CMakeLists.txt`).
- No public RHI, C ABI, C# SDK, Editor, or Android shader boundary changes. Recorded in [ADR 0369](../adr/0369-specular-gi-lds-pair-packed-variance-and-two-pass-atrous.md).

## Acceptance Criteria

1. `estimateSpecularGiBudgetBytes({1920, 1080}) <= kDeferredSpecularGiBudget` (`30 MiB`), verified by unit test in `tests/renderer/diffuse_gi_tests.cpp`.
2. GPU test (`tests/vulkan_backend/specular_gi_gpu_tests.cpp`):
   - Rough-glossy (`roughness = 0.35`) Cornell reflector spatial variance strictly improves with 2-pass variance-guided SVGF while sharp mirror (`roughness = 0.04`) preserves edge contrast.
   - `Continuous` light-color sweep converges specular reflection within `<= 6` frames (`> 75%` toward target hue) with zero NaN/Inf.
   - Emissive surface-cache revision bump triggers fast specular + surfel response.
3. Full Release suites, `168/168` image regression, Debug Fatal-VVL (`0` errors), Android `arm64-v8a`, SPIR-V 1.0 purity, and Bistro `1080p` `build-prof` perf gate pass.
