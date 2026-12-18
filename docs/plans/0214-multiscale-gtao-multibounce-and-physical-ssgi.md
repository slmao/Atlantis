# Plan 0214 — Multi-Scale Horizon GTAO, Multi-Bounce Diffuse AO, and Screen-Space Perspective-Correct Physical SSGI

- **Spec:** [Spec 0214](../specs/0214-multiscale-gtao-multibounce-and-physical-ssgi.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** Approved jointly with [Spec 0214](../specs/0214-multiscale-gtao-multibounce-and-physical-ssgi.md) and [ADR 0255](../adr/0255-multiscale-gtao-multibounce-and-2d-physical-ssgi.md) ([PR #600](https://github.com/slmao/Atlantis/pull/600) merged as `c927a943`, 2026-12-19), explicitly authorizing implementation through verification and a review-ready PR.

## Objective

Implement the Dual-Scale Tangent-Plane GTAO, shared Jimenez Multi-Bounce Diffuse
AO, and 2D screen-space perspective-correct physical SSGI shaders across Forward
and Deferred paths with zero C++ descriptor or allocation changes, then verify
physical invariants, parity, Fatal VVL cleanliness, regression tests, and
performance gates.

## Milestones / Task Breakdown

1. **R1 (Dual-Scale GTAO & 5×5 cross-bilateral resolve).** Upgrade
   `shaders/ambient_occlusion/ambient_occlusion.slang` (`ao_evaluate` and
   `ao_resolve` branches) to 4-slice IGN-jittered dual-scale tangent-plane GTAO
   (`R_near = 0.55 m`, 4 steps/side, `maxPx = 64`; `R_far = 2.5 m`, 6 steps/side,
   `maxPx = 220`; tangent-plane falloff + foreground depth-jump attenuation) and
   5×5 plane/depth/normal cross-bilateral upsampling. Keep `RGBA8Unorm` red-channel
   output, descriptor bindings, and 32-byte push constants unchanged.
2. **R2 (Shared Jimenez Multi-Bounce Diffuse AO).** Add `evaluatePbrMultiBounceAo`
   to `shaders/common/pbr_surface.slang`. Wire it identically into Forward
   `shaders/pbr_ibl/pbr_ibl.slang` and `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang`
   and Deferred `shaders/deferred_opaque_probe/resolve.slang` (and shared helper
   in `diffuse_lighting.slang` as needed), keeping raw `aoVis` as the input to
   Lagarde `evaluatePbrSpecularOcclusion`.
3. **R3 (2D Perspective-Correct Physical SSGI Trace & Compose).** Upgrade
   `shaders/screen_space_diffuse_gi/ssgi_trace.slang` and `ssgi_compose.slang`
   (both `ATLANTIS_DEFERRED_SSGI` and Forward branches) to 4 IGN-stratified
   cosine-weighted rays × 20 power-spaced 2D screen-space perspective-correct
   steps (`maxDist = 16.0 m`, 2-step binary refinement, foreground pass-through,
   backface occlusion, exposure-invariant firefly clamping, unbiased
   `float4(pi * radSum / N, hitCoverage)` encoding), 5×5 plane/depth/normal
   bilateral reconstruction, and energy-conserving hemisphere-partition
   composition (removing the legacy `0.50` cap and `18%` clamp). Confirm
   `shaders/CMakeLists.txt` source dependencies cover every touched include.
4. **Verification, GPU tests & PR.** Add targeted Spec 0214 GPU tests in
   `tests/runtime/runtime_smoke_gpu_tests.cpp` (open-sky neutrality, concave
   occlusion & multi-bounce monotonicity, 2D SSGI color bleed & dark-enclosure
   occlusion on Deferred and Forward, zero NaN/Inf/negative HDR under Fatal VVL).
   Build Windows Release and Android targets, run unit/shader/GPU/image-regression
   suites, run Bistro 5-view live verification and active-AO+SSGI studio checks,
   and run `atlantis_runtime --gate --applies` plus the selected Windows
   performance gate.

## Files / Modules Touched (expected)

| Area | Planned scope |
|---|---|
| Ambient Occlusion Shaders | `shaders/ambient_occlusion/ambient_occlusion.slang` (`ambient_occlusion_resolve.slang` includes it unchanged). |
| Shared PBR & Forward/Deferred AO Wiring | `shaders/common/pbr_surface.slang`, `shaders/pbr_ibl/pbr_ibl.slang`, `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang`, `shaders/deferred_opaque_probe/resolve.slang`, `shaders/deferred_opaque_probe/diffuse_lighting.slang`. |
| SSGI Shaders & Build Deps | `shaders/screen_space_diffuse_gi/ssgi_trace.slang`, `shaders/screen_space_diffuse_gi/ssgi_compose.slang`, and `shaders/CMakeLists.txt` (only if an include dependency entry needs updating; no sampler-count or push-constant change). |
| Tests | `tests/runtime/runtime_smoke_gpu_tests.cpp` (new `[spec0214]` GPU physical & parity tests; verify existing `[spec0212]` and `[ssgi]` tests pass unmodified), plus `tests/shader_system/` contract verification. No `src/` C++ renderer/RHI/RenderGraph changes expected, and no `tests/image_regression/` golden changes expected. |

## Sequencing & Dependencies

1. Merge this design PR (`Spec 0214` + `Plan 0214` + `ADR 0255`) after explicit
   joint human review before modifying any shader or test file.
2. Implement Milestones 1, 2, and 3 together in one cohesive implementation PR
   so `resolve.slang` and `ssgi_compose.slang` always agree on the exact
   multi-bounce diffuse baseline already written into `hdr_color`.
3. Separate any post-merge Bistro published scene update (v2 `.aenv` promotion /
   interior lamp calibration) into a follow-up step outside this PR.

## Verification Checklist

- [ ] **R1 (Dual-Scale GTAO & 5×5 resolve).** All AO shaders compile cleanly via
  `atlantis_shader_compiler` + `spirv-val` with unchanged reflection (1 and 2
  samplers, 32-byte push constants). GPU test confirms open flat plane stays near
  neutral (`vis >= 0.98`) and concave corner/enclosure occludes cleanly with zero
  foreground halo artifacts.
- [ ] **R2 (Multi-Bounce Diffuse AO & Forward/Deferred parity).** GPU test
  confirms high-albedo surfaces retain higher effective diffuse visibility than
  dark-albedo surfaces at identical geometric AO, while Lagarde specular
  occlusion continues using raw `aoVis`. Existing Spec 0212 R3 test confirms
  Forward vs Deferred IBL+AO parity (`meanAbsDiff < 0.25`, `over2Pct < 1.0%`)
  and `kOmitEnvironmentSpecular` additive isolation under Fatal VVL.
- [ ] **R3 (2D Perspective-Correct Physical SSGI).** All Forward (`ssgi/trace`,
  `ssgi/compose`) and Deferred (`deferred/ssgi_trace`, `deferred/ssgi_compose`,
  `deferred/ssgi_compose_ao`) variants pass `spirv-val` and descriptor contract
  tests with unchanged sampler counts (`3/4` Forward, `4/7/8` Deferred). GPU
  tests verify lit-wall bounce color bleed, dark-enclosure SH occlusion,
  no-environment fallback safety, and zero NaN/Inf/negative HDR on both Deferred
  and Forward paths under Fatal VVL.
- [ ] **Regression & Image Quality.** All 161 `atlantis_image_regression_gpu_tests`
  pass with zero golden edits. Non-Bistro showcase scenes (`integrated_showcase_demo`,
  `pbr_materials_showcase`) with active AO+SSGI+TAA show clean open-sky lighting
  and zero VVL warnings. Local isolated Bistro 5-view live verification confirms
  ~`19.76` 5V RGB8 MAE (`−2.76` vs Spec 0212), ~`−42%` 3-view shadow HDR1k,
  zero bad HDR pixels, and `<= 3.2 ms` 1080p AO+SSGI GPU cost on RX 7900 XT.
- [ ] **Portability, Validation & Performance Gate.** Clean Windows Release and
  Android builds, zero Vulkan Validation Layer warnings/errors on all GPU tests,
  zero new GPU allocations, and `atlantis_runtime --gate --applies` + selected
  Windows performance gate executed with raw verdicts recorded in the PR.

## Rollback Plan

Revert the single implementation PR cleanly; all modified `.slang` shaders
return to their `5cdcb4d3` implementations. Because no C++ API, scene schema,
cooked asset schema, or golden image changes, rollback requires zero asset
re-cooking or data migration.

## Definition of Done

Follow [docs/process/definition-of-done.md](../process/definition-of-done.md).
Record build commands, unit/shader/GPU/image-regression test results, Android
build confirmation, Vulkan Validation Layer status, Bistro 5-view live metrics,
and performance gate verdict in the implementation PR.
