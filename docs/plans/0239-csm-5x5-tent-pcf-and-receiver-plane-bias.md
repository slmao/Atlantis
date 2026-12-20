# Plan 0239 — Cascaded Directional Shadow 5×5 Tent PCF via `GatherRed` and Uniform-Flow Receiver-Plane Depth Bias

- **Status:** Draft
- **Spec:** [Spec 0239](../specs/0239-csm-5x5-tent-pcf-and-receiver-plane-bias.md)
- **ADR:** [ADR 0280](../adr/0280-csm-5x5-tent-pcf-gather-and-receiver-plane-bias.md)
- **Author:** Antigravity
- **Created:** 2026-12-20

## File Scope

| File | Change | Maps to |
|---|---|---|
| `shaders/common/directional_shadow.slang` | Add `computeTent5x5Weights`, uniform-flow `dWorldDx`/`dWorldDy` geometric RPB, tightened CSM bias (`0.20 + 0.35·sinθ`), and tile-clamped `3×3` `GatherRed` `5×5` Tent PCF; keep legacy single-map and `shadowPcf == 0` paths intact | R2, R3, R4, R5 |
| `shaders/deferred_opaque_probe/resolve.slang` | Compute `dWorldDx = ddx(worldPosition)`, `dWorldDy = ddy(worldPosition)` before directional-light loop and pass to `computeShadowFactor` | R1, R4 |
| `shaders/pbr_direct_lit/pbr_direct_lit.slang`, `shaders/pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.slang` | Compute `dWorldDx`/`dWorldDy` from `input.worldPosition` after `alphaCutoff` discard (before directional-light loop) and pass to `computeShadowFactor` | R1, R4 |
| `shaders/pbr_ibl/pbr_ibl.slang`, `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang` | Compute `dWorldDx`/`dWorldDy` from `input.worldPosition` after `alphaCutoff` discard (before directional-light loop) and pass to `computeShadowFactor` | R1, R4 |
| `tests/runtime/runtime_smoke_gpu_tests.cpp` | Add Fatal-VVL `[spec0239]` GPU test verifying Forward & Deferred CSM `5×5` Tent PCF smooth monotonic penumbra transition, sloped-receiver acne-free lit surface (`RPB`), tile-boundary safety, and `shadowPcf == 0` hard-edge invariance | R1–R5 |

*(Zero C++ engine library, RHI, Asset System, scene/artifact schema, or golden image files are modified.)*

## Ordered Tasks

1. **T1 — Shared CSM filter & caller shaders (R1–R5):** Update `shaders/common/directional_shadow.slang` and the 5 receiver shaders (`resolve.slang`, `pbr_direct_lit*.slang`, `pbr_ibl*.slang`). Compile all Windows and Android shader targets through `atlantis_shader_compiler` + `spirv-val`, and run `atlantis_shader_system_tests` + `pbr_reflection_cross_check_tests`.
2. **T2 — Fatal-VVL GPU verification test (R1–R5):** Add `[spec0239]` GPU test in `tests/runtime/runtime_smoke_gpu_tests.cpp` exercising sloped-surface acne resistance, smooth multi-level `5×5` Tent penumbra gradient, Forward/Deferred CSM parity, and hard-shadow (`shadowPcf == 0`) fallback.
3. **T3 — Full verification, Android cross-compile, perf gate & Bistro 5-view check (R4, R5):** Build full Windows Release Ninja and Android `arm64-v8a` (`libatlantis_runtime_host.a`); run `tests/shader_system`, `tests/renderer`, `tests/runtime -LE gpu`, `tests/runtime -L gpu` (Fatal VVL), and `tests/image_regression` (expecting `0` golden diffs); run `atlantis_runtime --gate --applies` and selected Windows performance gate (`-DATLANTIS_PROFILING=ON -DATLANTIS_PROFILING_TRACY=OFF`); capture live 5-view Bistro comparison (`01`–`05`, zero shader overrides, `dEV = 0`, `0` badHDR), visually inspect comparison & 1:1 shadow-crop plates, and archive under `content/bistro-unity/Alignment/P5.32/`.

## Verification Checklist

- [ ] `R1`: All 5 directional-shadow receiver shaders evaluate `ddx`/`ddy` of `worldPosition` before light/cascade loops and pass them into `computeShadowFactor`; all shader targets compile and pass `spirv-val`.
- [ ] `R2`: Tightened CSM bias (`0.20 + 0.35·sinθ`) and clamped orthographic geometric RPB (`±2.5·texelWorld / depthSpan`, finite-guarded) produce zero sloped-surface self-shadowing acne in `[spec0239]` GPU tests and Bistro live captures.
- [ ] `R3`: `3×3` `GatherRed` `5×5` Tent PCF matches exact `6×6` tent weights, stays strictly clamped inside each cascade's atlas tile with zero cross-tile bleed, and produces smooth monotonic penumbras in both Forward and Deferred paths.
- [ ] `R4`: `tests/runtime -L gpu` (Fatal VVL), `tests/runtime -LE gpu`, and `tests/image_regression` pass with `0` golden refreshes required; single-map (`camera._pad1.y <= 1u`) and `shadowPcf == 0` behavior remain unchanged.
- [ ] `R5`: Windows Release and Android `arm64-v8a` builds are warning-free; official `--gate` executed and reported honestly; live 5-view Bistro verification confirms `0` badHDR, 3/3 exterior improvement (`~8.62` 5V MAE vs `8.8139`), `0.0000` interior regression, and clean visual inspection archived under `content/bistro-unity/Alignment/P5.32/`.

## Rollback Plan

Revert the single implementation commit: `directional_shadow.slang` and the 5 receiver shaders return to ADR 0271's 4-tap `2×2` CSM PCF and `(0.75 + 1.25·sinθ)` bias with zero data, API, or golden migration.
