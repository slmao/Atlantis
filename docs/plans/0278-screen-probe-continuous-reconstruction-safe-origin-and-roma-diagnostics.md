# Plan 0278 — Continuous Screen Probe Reconstruction, Safe Geometric Ray Origin & ROMA Attribution Diagnostics (Wave 7A)

- **Spec:** [Spec 0278](../specs/0278-screen-probe-continuous-reconstruction-safe-origin-and-roma-diagnostics.md)
- **ADR:** [ADR 0315](../adr/0315-screen-probe-continuous-reconstruction-and-adaptive-geometric-origin.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Joint Human Review:** Approved (user, 2026-12-22; Q1/Q2 confirmed as recommended)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Wave 7A: fix `16 px` tile-seam / fallback-pop discontinuities and blind `18.75 cm` ray-origin piercing in the existing `ProbeHybrid` Screen Probe shaders (`0 B` extra VRAM, `0` new shaders), then run fixed-point attribution diagnostics and real-scene seam/motion measurements to produce a data-backed Go/No-Go decision for Wave 7B Surfel GI.

## Milestones / Task Breakdown

1. **M1 — Continuous Zero-Boundary Reconstruction Kernel (R1):**
   - Update `evaluateScreenProbeIrradiance()` in `shaders/diffuse_gi/roma_common.slang`: replace the truncated `exp(-1.5 * dot(dPx, dPx))` `2×2` weight with continuous zero-at-boundary bilinear tent weights (`bw` strictly `0.0` at `baseTile` switch edges) + smooth `planeW * normW * depthW * conf` gates, remove the divergent `3×3` fallback branch (user-approved Option 1 after Bistro 1080p micro-benchmark), and preserve unnormalized support confidence in `Cs = saturate(sumSupport)` for continuous hand-off to `WorldProbe`.
   - Validate pure `OpCapability Shader` SPIR-V via `spirv-val --target-env vulkan1.0` & `spirv-dis`.
2. **M2 — Depth-Derived Geometric Normal & BOM-Checked Adaptive Safe Origin (R2):**
   - Add 4-tap minimum-gradient depth geometric-normal reconstruction (`reconstructGeometricNormalFromDepth`) and BOM-checked candidate stepping (`0.35h`, `0.70h`, `1.05h`, `1.45h`, clamped by `sp.camWorldPosAndBias.w`) in `shaders/diffuse_gi/screen_probe_update.comp.slang` (`WORLD_PROBE_SURFACE_CACHE` path; analytical Cornell path unchanged).
   - Use consistent `geoN` (`dot(geoN, worldN) >= 0.5`) as anchor coplanar normal to shield flat normal-mapped walls from filter/temporal fragmentation, and attenuate confidence when all candidates remain occupied.
3. **M3 — Fatal-VVL GPU Seam, Thin-Partition & Fixed-Point Attribution Tests (R3):**
   - Extend `tests/vulkan_backend/screen_probe_hybrid_gpu_tests.cpp` with a high-gradient `16 px` tile-seam ratio check (`<= 1.25`), smooth low-support fallback transition check, and Cornell thin-wall MAE/T90 regression check.
   - Extend `tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp` with a `128³` thin-partition (`1–2` voxel) safe-origin leak check under Fatal VVL.
   - Extend `tests/renderer/diffuse_gi_oracle/roma_geometry_oracle.{h,cpp}` and `tests/runtime/diffuse_gi_voxelizer_tests.cpp` with the fixed-point attribution evaluator (16-axis ROMA-2Z vs. 16-dir BOM-DDA vs. 128-ray cosine BOM-DDA + `full`/`no-emissive`/`no-point-lights`/`no-sky-escape` ablations).
4. **M4 — Warm-Lit Bistro Verification, Benchmark, Wave 7A→7B Decision & Full Gates (R1–R3):**
   - Measure warm-lit `bistro-unity/unity_interior` (`β = 0`) wall-sconce tile-seam ratio and camera-translation world-reprojected temporal residual before/after, plus fixed-point attribution on interior lamp/lintel samples.
   - Re-benchmark Bistro 1080p (`build-prof`: `ProbeHybrid` GPU p50/p95 `<= +0.05 ms` delta vs. Wave 6, `11.43 MiB` unchanged) and record the Wave 7A→7B Go/No-Go decision.
   - Run Windows Debug/Release, Android `arm64-v8a` (`atlantis_runtime_host`), `tests/shader_system`, `tests/renderer`, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, and `tests/image_regression -L gpu` (`163/163`).

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `shaders/diffuse_gi/roma_common.slang` | Continuous zero-boundary `2×2` bilinear kernel, smooth `depthW`, unnormalized support `Cs → WorldProbe` fallback (divergent `3×3` loop removed) | R1 |
| `shaders/diffuse_gi/screen_probe_update.comp.slang` | Depth-derived geometric normal (`reconstructGeometricNormalFromDepth`), BOM-checked adaptive safe ray origin (`0.35h–1.45h`), coplanar `geoN` anchor normal | R2 |
| `tests/vulkan_backend/{screen_probe_hybrid_gpu_tests.cpp,scene_surface_cache_gpu_tests.cpp}` | `16 px` tile-seam ratio & smooth fallback checks, `128³` thin-partition safe-origin check, Cornell MAE/T90 verification | R1–R3 |
| `tests/renderer/diffuse_gi_oracle/roma_geometry_oracle.{h,cpp}`, `tests/runtime/diffuse_gi_voxelizer_tests.cpp` | Fixed-point 16-axis ROMA vs. 16-dir DDA vs. 128-ray cosine DDA + component-ablation attribution harness | R3 |

## Sequencing & Dependencies

`M1 (Continuous Kernel)` → `M2 (Depth GeoNormal & Safe Origin)` → `M3 (GPU & Attribution Tests)` → `M4 (Bistro Measurements, Benchmark & Go/No-Go Gate)`. Builds on merged [Spec 0270](../specs/0270-async-scrolling-multibounce-and-dynamic-roma-gi.md).

## Verification Checklist

- [x] `R1`: `evaluateScreenProbeIrradiance()` uses zero-at-boundary `2×2` bilinear weights + continuous `depthW` + unnormalized `Cs → WorldProbe` fallback (divergent `3×3` loop removed per Bistro 1080p profiling & user Option 1 sign-off; Cornell `16 px` seam ratio `0.121 <= 1.25`, `ScreenWeight > 0.70`, zero `sumW < 1e-4` pops) with pure `OpCapability Shader` SPIR-V across all `13/13` GI SPIR-Vs (`0` new shaders, `0 B` extra VRAM).
- [x] `R2`: Depth-derived 4-tap geometric normal (`reconstructGeometricNormalFromDepth`) + BOM-checked adaptive safe origin (`computeSafeSurfaceOrigin`, `0.35h–1.45h`) prevents `128³` 1-voxel thin-partition piercing (`shieldedR < 0.20 * openR`, `0` VVL errors, `0` NaN/Inf) while preserving all Cornell thin-wall MAE & T90 checks (`atlantis_vulkan_backend_gpu_tests "[diffuse_gi]"`: `278,618/278,618` assertions in 5 cases).
- [x] `R3`: Fixed-point attribution complete — Cornell (`n=128`, `128³`): `roma16=0.7074`, `dda16=0.7058`, `dda128=0.7079`, `ref=0.7167` (`roma16-dda16` P95=`0.0041`, `dda128-ref` P95=`0.015`, **`dda16-dda128` P95=`5.3759` / P99=`5.7848`** → `99.7%` of localized emitter hotspots stem from fixed 16-dir angular undersampling, not ScreenProbe or ROMA-2Z); Interior surface-cache (`n=64`, `128³`): `roma16=0.3932`, `dda16=0.3833`, `dda128=0.4026` (ablations: `noEm -10.6%`, `noPt -41.3%`, `noSky -48.0%`). Warm-lit `bistro-unity/unity_interior` A/B: `dining_ceiling` 16 px seam `1.0074/1.0328 → 1.0008/1.0261`, post-pan `f0 maxLum255` `27.84 → 15.05` (`-45.9%`), `f4 maxLum255` `1.00/255`. **Wave 7A→7B Go/No-Go verdict: NO-GO on 5-pass persistent Surfel replacement** (attack 16-dir angular undersampling or advance to Wave 8 Far-Field 2nd Cascade instead).
- [x] Full gates: Bistro 1080p `build-prof` (`ProbeHybrid` ROMA-2Z: `DeferredResolve 1.180 ms` vs. Wave 6 `1.306 ms` [`-0.126 ms`], GI pass sum `1.478` vs. `1.587 ms` [`-0.109 ms`], `gpu_busy` Δ `+2.541` vs. `+2.629 ms` [`-0.088 ms`], `gpu_span_ms` Δ `+1.353 ms` [`+0.029 ms <= +0.05 ms` vs. Wave 6], `screen_probe_update 0.136 ms` [`3.79×` faster than BOM-DDA `0.516 ms`], `11.43 MiB` unchanged), Windows Release (`tests/shader_system` `59/59`, `tests/renderer` `78/78`, `tests/vulkan_backend -L gpu` `56/56`, `tests/runtime -L gpu` `114/114`, `tests/image_regression -L gpu` `163/163`), Windows Debug GI unit tests (`34` + `114,884` + `10,885` assertions), and Android `arm64-v8a` (`atlantis_runtime_host`) all pass.

## Rollback Plan

Revert the PR commit(s): `Legacy` and `ProbeWorld` are untouched; zero RHI, RenderGraph, C++/C API, buffer-layout, shader-manifest, or golden changes.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
