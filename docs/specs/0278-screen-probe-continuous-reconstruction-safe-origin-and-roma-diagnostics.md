# Spec 0278 — Continuous Screen Probe Reconstruction, Safe Geometric Ray Origin & ROMA Attribution Diagnostics (Wave 7A)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Approval:** Approved (user, 2026-12-22; Q1/Q2 confirmed as recommended)
- **Related Plan(s):** [Plan 0278](../plans/0278-screen-probe-continuous-reconstruction-safe-origin-and-roma-diagnostics.md)
- **Related ADR(s):** [ADR 0315](../adr/0315-screen-probe-continuous-reconstruction-and-adaptive-geometric-origin.md) (amends [ADR 0300](../adr/0300-screen-probe-tile-reconstruction-and-probe-hybrid-diffuse-gi.md) D3/D4)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Wave 7A is the low-cost, zero-VRAM diagnostic and quality-hardening gate preceding any Wave 7B Surfel GI prototype. It eliminates the two verified defects in the Wave 6 `ScreenProbe` path—(1) truncated-Gaussian `16 px` tile-group seams and the hard `sumW < 1e-4` fallback pop in `evaluateScreenProbeIrradiance()`, and (2) blind `1.5·voxelH` (`18.75 cm`) shading-normal ray-origin offsets that can pierce thin walls/fixtures—and adds a fixed-point GI attribution suite (16-axis ROMA-2Z vs. 16-dir BOM-DDA vs. 128-ray cosine BOM-DDA + component ablations) to produce a data-driven Go/No-Go decision on Wave 7B Surfel GI.

## Motivation / Problem Statement

Auditing Wave 6 ([Spec 0270](0270-async-scrolling-multibounce-and-dynamic-roma-gi.md)) against the Surfel GI validation proposal (`Atlantis_Wave7_Surfel_GI_Prototype.md`) surfaced two concrete shader bugs and one attribution gap:
1. **Truncated spatial kernel & hard fallback switch (`shaders/diffuse_gi/roma_common.slang:351,362`):** The `2×2` query multiplies each tile by `exp(-1.5 * dot(dPx, dPx))`, which remains `~0.223` (non-zero) at the `16 px` tile-group boundary where `baseTile` increments, producing subtle `16 px` grid seams across steep lighting gradients; `if (sumW < 1e-4)` then hard-switches to a `3×3` fallback loop, causing discrete pops.
2. **Shading-normal & fixed `18.75 cm` ray origin (`screen_probe_update.comp.slang:80,117`, `diffuse_gi.cpp:805`):** On `128³` (`16×8×16 m`), `1.5·voxelH = 18.75 cm` along a normal-mapped shading normal can punch past thin interior partitions or lamp brackets (`< 18.75 cm`), and high-frequency normal maps can break coplanar neighbor/temporal gates on flat surfaces.
3. **Unattributed residual error:** Without isolating spatial-kernel error, ray-origin error, fixed 16-axis angular undersampling, and cache-persistence error on identical fixed points and camera motion, building a 5-pass Surfel cache risks solving the wrong bottleneck.

## Goals

- Eliminate `16 px` tile-group switch seams and `3×3` fallback pops in `evaluateScreenProbeIrradiance()` with `0 B` extra VRAM, `0` new shaders, and negligible GPU cost (`<= +0.05 ms` @ 1080p).
- Reconstruct screen-space geometric normals from `sceneDepth` (`0` extra GBuffer RT) and compute BOM-checked safe adaptive ray origins (`<= 1.5h`) to prevent thin-wall piercing without re-introducing self-intersection.
- Quantify residual error across 16-axis ROMA-2Z, 16-dir BOM-DDA, 128-ray cosine BOM-DDA, and lighting-component ablations, plus Bistro wall-sconce seam ratio, camera-translation temporal residual, and Cornell thin-wall MAE/T90, to gate Wave 7B.

## Non-Goals

- Implementing a persistent Surfel pool, screen-tile Surfel index, or `DiffuseGiMode::ProbeSurfel` (deferred to Wave 7B only if Wave 7A diagnostics justify it).
- Adding GBuffer render targets, new shaders, RHI/RenderGraph API changes, `dispatchIndirect`, far-field cascades, or modifying `Legacy`/`ProbeWorld` behavior or any of the `163/163` existing goldens.

## Requirements

### Functional

- **R1 (Continuous Zero-Boundary Screen Probe Reconstruction).**
  - Replace the truncated Gaussian in `evaluateScreenProbeIrradiance()` (`shaders/diffuse_gi/roma_common.slang`) with a continuous bilinear tent kernel over the `2×2` `baseTile` window (`bw = (dx==0 ? 1-fx : fx) * (dy==0 ? 1-fy : fy)`, strictly `0.0` at tile-group switch boundaries), keeping normal (`dot > normalCosMin`), plane (`planeOff < planeTol`), and continuous relative-depth (`depthW = saturate((0.12 - zRel) * 40)`) gates.
  - Remove the hard `if (sumW < 1e-4)` `3×3` fallback jump entirely (confirmed by Bistro 1080p micro-benchmark: any divergent `3×3` fallback costs `+0.105..0.211 ms` across grazing/normal-mapped waves, whereas zero-boundary `2×2` + unnormalized `Cs` saves `-0.123 ms` in `DeferredResolve` with identical visual and GPU test parity).
  - Retain unnormalized effective support in `Cs = saturate(sumSupport)` (`sumSupport += saturate(bw * 4.0) * quality`) so low-support silhouette/edge pixels smoothly blend into `WorldProbe` (`lerp(worldIrr, screenIrr, Cs)`) with zero threshold pops.

- **R2 (Depth-Derived Geometric Normal & BOM-Checked Adaptive Safe Origin).**
  - Add a depth-based geometric normal helper in `shaders/diffuse_gi/screen_probe_update.comp.slang` using cardinal `sceneDepth` neighbor taps (minimum-depth-gradient pair cross-product oriented toward `worldN`, falling back to `worldN` on `> 5%` depth discontinuities; `0` extra GBuffer RT).
  - On the real-scene surface-cache path (`WORLD_PROBE_SURFACE_CACHE`), select the `ScreenProbe` ray origin along `geoN` by stepping through bounded candidates (`0.35h`, `0.70h`, `1.05h`, `1.45h`, capped by `sp.camWorldPosAndBias.w`) and picking the first voxel outside the occupied BOM shell via `bomPointToVoxel()`; if all candidates remain occupied (tight crevice / thin sheet), clamp conservatively (`0.5h`) and attenuate confidence rather than piercing blindly through thin geometry.
  - Use `geoN` (when consistent with `worldN`, `dot(geoN, worldN) >= 0.5`) as the anchor's coplanar normal so high-frequency normal maps do not fragment flat-wall temporal reprojection or `5×5` filtering. Preserve analytical Cornell path parity (`!WORLD_PROBE_SURFACE_CACHE`).

- **R3 (Fixed-Point Attribution Diagnostics & Wave 7A→7B Go/No-Go Gate).**
  - Add deterministic Fatal-VVL GPU tests in `tests/vulkan_backend/screen_probe_hybrid_gpu_tests.cpp` and `tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp` verifying: (a) `16 px` tile-seam continuity (`seamRatio <= 1.25`, no `sumW < 1e-4` discontinuity), (b) thin-partition (`1–2` voxel) safe origin blocking without self-intersection regression, and (c) Cornell thin-wall MAE & T90 non-regression.
  - Add a reusable fixed-point attribution diagnostic harness (`tests/renderer/diffuse_gi_oracle/` + test case in `tests/runtime/diffuse_gi_voxelizer_tests.cpp`) evaluating identical fixed surface points on the exact voxelized `SceneSurfaceCacheUpload` across: (1) 16-axis ROMA-2Z, (2) 16-direction BOM-DDA, (3) 128-ray cosine-weighted BOM-DDA, and (4) GI ablations (`full`, `no-emissive`, `no-point-lights`, `no-sky-escape`), reporting P50/P95/P99 positive error.
  - During verification, capture warm-lit `bistro-unity/unity_interior` (`β = 0`, fixed exposure/camera/volume) before/after wall-sconce tile-seam ratio, camera-translation world-reprojected temporal residual, and Bistro 1080p `build-prof` GPU p50/p95 to emit an explicit Wave 7A→7B Go/No-Go report.

### Non-functional

- **Performance & VRAM:** `0 B` extra GPU VRAM (`11.43 MiB < 26 MiB` @ 1080p `128³` `ProbeHybrid`); Bistro 1080p `ProbeHybrid` GPU p50 delta `<= +0.05 ms` vs. Wave 6 (`+1.324 ms` baseline).
- **Purity & Compatibility:** Pure `OpCapability Shader` SPIR-V (`0` `Int16`/`Float16`); zero new shaders (all manifest ceilings unchanged); `0` NaN/Inf; `ScreenProbeAnchorGpu` (`48 B`) / `ScreenProbeParamsGpu` (`224 B`) / `WorldProbeParamsGpu` (`192 B`) and Fragment RO SSBO bindings `b10..13` unchanged; Windows Debug/Release, Android `arm64-v8a` (`atlantis_runtime_host`), `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, and `tests/image_regression -L gpu` (`163/163`) all pass under Fatal VVL.

## Proposed Design

- **Shaders:** Update `shaders/diffuse_gi/roma_common.slang` (`evaluateScreenProbeIrradiance` zero-boundary `2×2` bilinear + continuous depth gate + unnormalized support `Cs` directly blending into `WorldProbe`, removing the divergent `3×3` fallback loop) and `shaders/diffuse_gi/screen_probe_update.comp.slang` (4-tap depth geometric normal + BOM-checked adaptive safe origin). Zero new shaders or descriptor bindings.
- **Tests & Diagnostics:** Extend `tests/vulkan_backend/{screen_probe_hybrid_gpu_tests.cpp,scene_surface_cache_gpu_tests.cpp}`, `tests/renderer/diffuse_gi_oracle/roma_geometry_oracle.{h,cpp}`, and `tests/runtime/diffuse_gi_voxelizer_tests.cpp` with seam-continuity, thin-wall safe-origin, and 16-axis vs. 128-ray BOM-DDA + component-ablation attribution checks.

## Architectural Impact

Refines [ADR 0300](../adr/0300-screen-probe-tile-reconstruction-and-probe-hybrid-diffuse-gi.md) D3/D4 (continuous zero-boundary reconstruction kernel, depth-derived geometric normal, and BOM-checked adaptive safe origin) and establishes the quantitative Wave 7A→7B Surfel Go/No-Go gate; recorded in [ADR 0315](../adr/0315-screen-probe-continuous-reconstruction-and-adaptive-geometric-origin.md). Zero RHI, Vulkan Backend, RenderGraph, C++/C API, buffer-layout, VRAM, or shader-count changes.

## Alternatives Considered

See [ADR 0315](../adr/0315-screen-probe-continuous-reconstruction-and-adaptive-geometric-origin.md).

## Testing & Verification Plan

- **CPU / Oracle Attribution (`tests/renderer`, `tests/runtime`):** Fixed-point 16-axis ROMA-2Z vs. 16-dir BOM-DDA vs. 128-ray cosine BOM-DDA + component ablations (`full` / `no-emissive` / `no-point-lights` / `no-sky-escape`).
- **Fatal-VVL GPU Tests (`tests/vulkan_backend -L gpu`):** High-gradient `16 px` seam ratio (`<= 1.25`), smooth low-support fallback transition, thin-partition safe-origin leak suppression, Cornell thin-wall MAE & T90 non-regression, `0` VVL errors, `0` NaN/Inf.
- **Real-Scene Visual & Performance Verification:** Warm-lit `bistro-unity/unity_interior` (`β = 0`) wall-sconce seam ratio & camera-translation temporal residual before/after; Bistro 1080p `build-prof` p50/p95 check; Wave 7A→7B Go/No-Go summary.
- **Regression Gates:** Windows Debug/Release, Android `arm64-v8a` (`atlantis_runtime_host`), `tests/shader_system`, `tests/renderer`, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, `tests/image_regression -L gpu` (`163/163`), and `spirv-val --target-env vulkan1.0` (`OpCapability Shader` only).

## Risks & Open Questions

- **Q1 (Geometric normal in `screen_probe_update` vs. `resolve`):** Reconstruct depth-based geometric normal in `screen_probe_update.comp.slang` (16×16 tile rate, ~0.002 ms) for ray origin and anchor coplanar normal, keeping `resolve.slang` free of extra per-pixel depth taps unless visual testing shows bumpy-wall normal-map plane rejections still visible? **(Recommended: yes — keep `resolve.slang` fast first)**
- **Q2 (Diagnostic harness location):** Keep the 128-ray cosine BOM-DDA + component-ablation fixed-point evaluator inside existing test/oracle binaries (`tests/renderer/diffuse_gi_oracle/` + `tests/runtime/diffuse_gi_voxelizer_tests.cpp`) so zero new runtime shaders or production CLI flags are added? **(Recommended: yes)**

## Out of Scope / Future Work

- Wave 7B `DiffuseGiMode::ProbeSurfel` persistent Surfel GI prototype (gated on Wave 7A attribution results).
- Wave 8 far-field second GI cascade (`64 m+`), runtime emissive material hot-update, and GPU dynamic/skinned mesh voxelization.
