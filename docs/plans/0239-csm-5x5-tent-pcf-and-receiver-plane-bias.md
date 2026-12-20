# Plan 0239 — Cascaded Directional Shadow 5×5 Tent PCF via `GatherRed` and Uniform-Flow Receiver-Plane Depth Bias

- **Status:** Approved (Design PR #648, `b8a5afb1`)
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

- [x] `R1`: All 5 directional-shadow receiver shaders (`resolve.slang`, `pbr_direct_lit*.slang`, `pbr_ibl*.slang`) evaluate `ddx`/`ddy` of `worldPosition` before light/cascade loops and pass them into `computeShadowFactor`; all Windows & Android shader targets compile cleanly and pass `spirv-val`, `tests/renderer` (`67/67`), and `tests/shader_system` (`54/55` passed; Test #49 `1,599/1,600` assertions — the single `androidEntries.size() == 42 != 41` failure is a verified pre-existing base failure from `f401cd3a` / PR #647 adding `ui_batch`).
- [x] `R2`: Tightened CSM bias (`0.20 + 0.35·sinθ`) and clamped orthographic geometric RPB (`±2.5·texelWorld / max(depthSpan, 0.001)`, finite-guarded) produce `0 / 9,600` grazing-angle acne pixels in `[spec0239]` Fatal-VVL GPU test (`8,623` shadowed pixels) and zero self-shadowing acne in live Bistro captures.
- [x] `R3`: `3×3` `GatherRed` `5×5` Tent PCF matches exact `6×6` tent weights, stays strictly clamped inside each cascade's atlas tile with zero cross-tile bleed, and produces smooth monotonic penumbras in both Forward (`20 → 616` penumbra px) and Deferred (`18 → 683` penumbra px) with Forward/Deferred parity `MAE = 0.020 / 255`.
- [x] `R4`: `tests/runtime -L gpu` (`105/105`, Fatal VVL, including `[spec0239]` `128/128` assertions and `[spec0230]` `107/107` assertions), `tests/runtime -LE gpu` (`482/482`, 1 content-gated skip), and `tests/image_regression` (`222/222`, 7 content-gated/provenance skips, **0 golden refreshes**) all pass; single-map (`camera._pad1.y <= 1u`) and `shadowPcf == 0` behavior remain unchanged (`V04`/`V05` interior delta `0.0000`).
- [x] `R5`: Windows Release Ninja (`1,139/1,139` targets) and Android `arm64-v8a` (`libatlantis_runtime_host.a`, `libatlantis_runtime_android.so`, `libatlantis_runtime_capi.so`, NDK `29.0.14206865` `android-29`) builds are warning-free; official `--gate --applies` matched the 5 receiver shaders and `--gate --scene integrated_showcase_demo --json` (`ATLANTIS_PROFILING=ON`, `TRACY=OFF`) completed `conformant: true`, `verdict: "incomparable"`, `exit_code: 5` (host RX 7900 XT driver `2.0.424` vs committed baseline `2.0.416`; raw `--benchmark` `cpu_active_ms p50 = 0.134 ms`, `gpu_busy_ms p50 = 0.319 ms`); live 5-view Bistro verification (zero overrides, `dEV = 0`, `.aenv` v3) confirms `0` badHDR, 3/3 exterior improvement (`Ext 10.0017 → 9.6841`, `5V 8.8139 → 8.6233`, `−0.1906`), `0.0000` interior regression, and clean visual inspection archived under `content/bistro-unity/Alignment/P5.32/`.

## Rollback Plan

Revert the single implementation commit: `directional_shadow.slang` and the 5 receiver shaders return to ADR 0271's 4-tap `2×2` CSM PCF and `(0.75 + 1.25·sinθ)` bias with zero data, API, or golden migration.
