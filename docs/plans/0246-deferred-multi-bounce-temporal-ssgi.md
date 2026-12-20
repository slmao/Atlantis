# Plan 0246 — Deferred Multi-Bounce Temporal SSGI

- **Status:** Approved (Design PR #654, `02812380`)
- **Spec:** [Spec 0246](../specs/0246-deferred-multi-bounce-temporal-ssgi.md)
- **ADR:** [ADR 0287](../adr/0287-deferred-multi-bounce-temporal-ssgi-and-ping-pong-history.md)
- **Author:** Antigravity
- **Created:** 2026-12-20

## File Scope

| File | Change | Maps to |
|---|---|---|
| `src/renderer/include/atlantis/renderer/deferred_frame.h` | Expand `DeferredDiffuseGiConstants` to 112 B (`previousClipFromCurrentView`, `exposureScale`, `frameIndex`, `historyValid`, `colorHistoryValid`); add `previousTrace`, `previousColor`, `linearSampler`, `traceIncoming` to `DeferredDiffuseGiInput` | R1, R2 |
| `src/renderer/include/atlantis/renderer/scene_render_pipeline.h` | Raise `kDeferredGiBudget` `22 → 26 MiB`; upgrade `DeferredGiResources` to ping-pong `trace[2]`, `initialized[2]`, `next`, `frameIndex`, `valid`, `previousClip`, `scene`, `cameraIdentity`, `linearSampler`; add `deferredGiConstants` / `deferredHasGi` to `PreparedLiveView` | R1, R2 |
| `src/renderer/src/deferred_frame.cpp` | Allocate `trace[0]` + non-isolated `trace[1]` + `linearSampler` in `prepareDeferredGi` under `kDeferredGiBudget`; configure `deferred/ssgi_trace` pipeline with 6 sampled bindings and 112 B push constants (`deferred/ssgi_compose[_ao]` 112 B) | R1, R2 |
| `src/renderer/src/view_effects.cpp` | Implement `deferredDiffuseGiConstants(...)` packing helper | R2 |
| `src/renderer/src/scene_render_pipeline.cpp` | Wire live GI history validity/invalidation, `previousClipFromCurrentView` reuse, `exposureScale`, ping-pong binding in `recordLiveView`, and flip/increment/reset in `commitLiveView` | R1, R2 |
| `src/renderer/src/renderer.cpp` | Declare shared `taa_history_previous` and `deferred_ssgi_history_previous` RenderGraph resources; bind slots 5 & 6 in `ssgi_trace` with `hdrColorTarget` fallback; transition `trace[curr]` to `ShaderRead` | R1, R2 |
| `src/runtime/src/frame_capture.cpp` | Keep isolated capture scratch single-frame (`trace[0]`, `historyValid = 0`, `colorHistoryValid = 0`, no live-history mutation) | R1 |
| `shaders/CMakeLists.txt` | Update `deferred/ssgi_trace` to `SAMPLER_COUNT 6 FRAGMENT_PUSH_BYTES 112` and `deferred/ssgi_compose[_ao]` to `FRAGMENT_PUSH_BYTES 112` | R2 |
| `shaders/screen_space_diffuse_gi/ssgi_common.slang` | Add Deferred 112 B `Constants` layout and `clampRadianceHsv` helper (Forward layout unchanged) | R2, R3 |
| `shaders/screen_space_diffuse_gi/ssgi_trace.slang` | Implement Deferred multi-bounce `fetchDonorRadiance`, `traceScreenRayDeferred` (pullback `P0`, smooth towards-eye UV budget, forward-only `dz` + 4-step bisection `0.10·z`, `prevBehind` miss), 16-frame R2 rotation, and exact half-texel temporal accumulation (Forward path unchanged) | R3, R4 |
| `shaders/screen_space_diffuse_gi/ssgi_compose.slang` | Read total `E / π` radiance from Deferred trace buffer and apply consistent `diffuseVisInBase` multi-bounce AO to total indirect diffuse (Forward path unchanged) | R4 |
| `tests/runtime/runtime_smoke_gpu_tests.cpp` | Update existing `gi.trace` assertions to `gi.trace[0]`/`gi.trace[1]` and add Fatal-VVL `[spec0246]` GPU test covering temporal convergence/noise drop, multi-bounce response, history reset on cut, cold-capture isolation, budget enforcement, and Forward invariance | R1–R5 |

## Ordered Tasks

1. **T1 — Renderer & Runtime ping-pong history + RenderGraph wiring (R1, R2):** Update `deferred_frame.h`, `scene_render_pipeline.h`, `deferred_frame.cpp`, `view_effects.cpp`, `scene_render_pipeline.cpp`, `renderer.cpp`, and `frame_capture.cpp`.
2. **T2 — Deferred SSGI Slang shaders & manifest update (R2–R4):** Update `shaders/CMakeLists.txt`, `ssgi_common.slang`, `ssgi_trace.slang`, and `ssgi_compose.slang`; verify all Windows and Android shader variants compile cleanly through `spirv-val`.
3. **T3 — Fatal-VVL GPU test & existing test updates (R1–R5):** Update `gi.trace` checks and add `[spec0246]` test in `tests/runtime/runtime_smoke_gpu_tests.cpp`.
4. **T4 — Full verification, Android cross-compile, perf gate & Bistro 5-view delivery (R1–R5):** Build Windows Release Ninja and Android `arm64-v8a` runtime libraries; run `tests/shader_system`, `tests/renderer`, `tests/runtime -LE gpu`, `tests/runtime -L gpu` (Fatal VVL), and `tests/image_regression` (`0` golden refreshes); run `atlantis_runtime --gate --applies` and selected Windows performance gate (`ATLANTIS_PROFILING=ON`, `TRACY=OFF`); capture & visually inspect live 5-view Bistro comparison + 1:1 crop plates (`dEV = 0`, `0` badHDR) and archive under `content/bistro-unity/Alignment/P5.33/`.

## Verification Checklist

- [x] `R1`: `DeferredGiResources` allocates ping-pong `trace[2]` on live views (`26,312,704 B <= 26 MiB` at 1080p; `3,194,880 B` at 640×360), single `trace[0]` on isolated captures (`2,588,672 B` at 640×360, zero live-history mutation), rejects `full - 1` atomically with `"ssgi-budget"`, resets cleanly on scene/camera/TAA resets, and passes all RenderGraph transitions under Fatal VVL (`tests/runtime -L gpu` `106/106`, including `[spec0212]`, `[spec0214]`, `[spec0246]` `113/113` assertions, and `Deferred TAA and DoF captures`).
- [x] `R2`: `static_assert(sizeof(DeferredDiffuseGiConstants) == 112)`, all Windows & Android shader targets compile cleanly and pass `spirv-val`, `tests/renderer` (`67/67`), and `tests/shader_system` (`54/55`; Test #49 `1,599/1,600` — single `androidEntries.size() == 42 != 41` failure is pre-existing from `f401cd3a` / PR #647 adding `ui_batch`).
- [x] `R3`: `[spec0246]` Fatal-VVL GPU test and live 5-view Bistro verification confirm multi-bounce donor feedback, zero `NaN`/`Inf`/negative HDR pixels (`badHDR = 0`), non-black backface/behind-surface behavior (`V03 10.9465 → 9.5516`, `−1.3949`), and clean TAA-off single-bounce fallback.
- [x] `R4`: `[spec0246]` Fatal-VVL GPU test confirms 16-frame ping-pong temporal accumulation, camera/scene-cut `frameIndex` reset, sky invariance (`skyMaxDiff == 0`), AO-on coupling, and `[spec0212]` confirms direct-only (`materialClass == 1.0`) compatibility; live Bistro trace Laplacian noise dropped `5.0×–6.4×` and correlation with Unity `ssgi.raw` rose to `0.70–0.85`.
- [x] `R5`: Windows Release Ninja (`1,139/1,139` targets) and Android `arm64-v8a` (`178/178`: `libatlantis_runtime_host.a`, `libatlantis_runtime_android.so`, `libatlantis_runtime_capi.so`, NDK `29.0.14206865` Clang 21 `android-29`) built with `0` warnings; `tests/runtime -LE gpu` (`482/482`), `tests/runtime -L gpu` (`106/106` Fatal VVL), and `tests/image_regression` (`222/222`, 7 content-gated/provenance skips, **0 golden refreshes**) passed; official `--gate --applies` matched 10 files and `--gate --scene integrated_showcase_demo --json` (`ATLANTIS_PROFILING=ON`, `TRACY=OFF`) completed `conformant: true`, `verdict: "incomparable"`, `exit_code: 5` (host RX 7900 XT driver `2.0.424` vs committed baseline `2.0.416`; raw `--benchmark` `cpu_active_ms p50 = 0.139 ms`, `gpu_busy_ms p50 = 0.317 ms`); live 5-view Bistro verification (`dEV = 0`, zero overrides) achieved **5/5 view improvement**: `5V MAE 8.6233 → 8.1733 (−0.4500)`, `Ext 9.6841 → 9.1612`, `Int 7.0322 → 6.6914`, `shift1 5.0930`, `0` badHDR, visually verified and archived under `content/bistro-unity/Alignment/P5.33/`.

## Rollback Plan

Revert the implementation commit: `kDeferredGiBudget` returns to `22 MiB`, `DeferredGiResources` reverts to a single `trace` target, and `deferred/ssgi_trace` / `deferred/ssgi_compose[_ao]` return to ADR 0229 / ADR 0255 D3 single-bounce behavior with zero asset, schema, or golden migration.
