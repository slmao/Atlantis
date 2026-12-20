# Plan 0248 — Deferred Full-Resolution Temporal GTAO

- **Status:** Approved (Design PR #657, `6dfe89dc`)
- **Spec:** [Spec 0248](../specs/0248-deferred-full-res-temporal-gtao.md)
- **ADR:** [ADR 0289](../adr/0289-deferred-full-res-temporal-gtao-and-ping-pong-history.md)
- **Author:** Antigravity
- **Created:** 2026-12-20

## File Scope

| File | Change | Maps to |
|---|---|---|
| `src/render_graph/src/execution.cpp` | Allow sampleable `RenderTarget` bindings with `incomingState == ResourceState::ShaderRead` to pass `hasOnlySubsequentShaderReads` as pre-produced while preserving all other checks | R1 |
| `tests/render_graph/execution_tests.cpp` | Add unit test verifying cross-frame `ShaderRead` sampleable `RenderTarget` read succeeds and non-sampleable / non-`ShaderRead` / same-pass read+write remain rejected | R1 |
| `src/renderer/include/atlantis/renderer/renderer.h` | Add 128 B `DeferredAmbientOcclusionConstants` and trailing defaulted Deferred AO history/constant fields on `AmbientOcclusionInput` | R2, R3 |
| `src/renderer/include/atlantis/renderer/scene_render_pipeline.h` | Raise `kDeferredExtendedPeakBudget` `152 → 168 MiB`; add ping-pong history, pipeline, sampler, and temporal/parameter tracking fields to `AmbientOcclusionResources`; declare `prepareDeferredAmbientOcclusionTargets` | R2, R3 |
| `src/renderer/src/deferred_frame.cpp` | Raise Deferred AO budgets (`Main 12 → 27 MiB`, `Filtered 22 → 38 MiB`); allocate full-res `ao_raw`, `ao_visibility_0`, live-only `ao_visibility_1`, `linearSampler`, and `deferred/ao_evaluate` + `deferred/ao_resolve` pipelines | R2, R3 |
| `src/renderer/src/view_effects.cpp` | Populate Deferred full-res `AmbientOcclusionInput` (`DeferredAmbientOcclusionConstants`, ping-pong target selection, `visibilityIncoming`, `useGbufferNormal`) | R2, R3 |
| `src/renderer/src/scene_render_pipeline.cpp` | Wire live Deferred AO history invalidation (scene, camera, `radius`/`maxRadiusPixels`, TAA reset, AO disable), `previousClipFromCurrentView`, and `commitLiveView` ping-pong flip/increment/reset | R2 |
| `src/renderer/src/renderer.cpp` | Wire Deferred `ao_evaluate` (`cameraUniformBuffer`, depth, `deferredRecords[1]`) and `ao_resolve` (depth, `ao_raw`, optional `ao_history_previous` in `ShaderRead`, `ao_visibility` `finalState = ShaderRead`) in `Renderer::drawFrame` | R1, R3 |
| `shaders/CMakeLists.txt` | Register `deferred/ao_evaluate` and `deferred/ao_resolve` under `GROUPS windows_deferred runtime` (`+2` unique fragment SPIR-Vs, `197 → 199 <= 200`; `android` untouched) | R3 |
| `shaders/ambient_occlusion/deferred_ambient_occlusion.slang` | Implement Deferred-only full-res 16-step G-Buffer-normal temporal GTAO evaluate + HDRP `4×4` bilateral & temporal resolve shader | R4 |
| `tests/runtime/runtime_smoke_gpu_tests.cpp` | Update `readDeferredAoFull` for ping-pong slot readback + layout tracking; refine `Spec 0228` Mask discard assertion to verify discarded right-half spheres cleanly alongside total occlusion drop; add Fatal-VVL `[spec0248]` GPU test covering G-Buffer normal sensitivity, ping-pong temporal convergence, camera/parameter/disable invalidation, cold-capture isolation, budget refusal, and Forward invariance | R1–R5 |

## Ordered Tasks

1. **T1 — RenderGraph cross-frame sampleable `RenderTarget` history support (R1):** Update `src/render_graph/src/execution.cpp` and add unit coverage in `tests/render_graph/execution_tests.cpp`.
2. **T2 — Deferred AO ping-pong targets, budgets & pipeline wiring (R2, R3):** Update `renderer.h`, `scene_render_pipeline.h`, `deferred_frame.cpp`, `view_effects.cpp`, `scene_render_pipeline.cpp`, and `renderer.cpp`.
3. **T3 — Deferred full-res temporal GTAO shader & manifest entry (R3, R4):** Create `shaders/ambient_occlusion/deferred_ambient_occlusion.slang` and register `deferred/ao_evaluate` / `deferred/ao_resolve` in `shaders/CMakeLists.txt`; verify `spirv-val` and shader manifest tests.
4. **T4 — Fatal-VVL GPU test & existing test updates (R1–R5):** Update `readDeferredAoFull` / `Spec 0228` and add `[spec0248]` GPU test in `tests/runtime/runtime_smoke_gpu_tests.cpp`.
5. **T5 — Full verification, Android cross-compile, perf gate & Bistro 5-view delivery (R1–R5):** Build Windows Release Ninja and Android `arm64-v8a`; run `tests/render_graph`, `tests/shader_system`, `tests/renderer`, `tests/runtime -LE gpu`, `tests/runtime -L gpu` (Fatal VVL), and `tests/image_regression` (`0` golden refreshes); run `atlantis_runtime --gate --applies` and selected Windows performance gate (`ATLANTIS_PROFILING=ON`, `TRACY=OFF`); capture & visually inspect live 5-view Bistro delivery plates (`dEV = 0`, `0` badHDR) and archive under `content/bistro-unity/Alignment/P5.34/`.

## Verification Checklist

- [x] `R1`: `tests/render_graph` (`137/137`) passes including new `[spec0248]` cross-frame `ShaderRead` sampleable `RenderTarget` history test and all rejection guards (non-sampleable, non-`ShaderRead`, untagged).
- [x] `R2`: `[spec0248]` Fatal-VVL GPU test confirms live 3-target vs isolated 2-target allocation, `Main <= 27 MiB` (`26,738,688 B` at 1080p) / `Filtered <= 38 MiB`, atomic `"ao-budget"` refusal with zero leaked targets, history invalidation on `radius` edit / scene reload / AO disable while preserving history on `intensity` edit, and cold-capture isolation (`historyValid == 0`, live history bit-identically untouched).
- [x] `R3`: `static_assert(sizeof(DeferredAmbientOcclusionConstants) == 128)`, Windows & Android shaders compile cleanly through `spirv-val`, `tests/shader_system` (`55/55`, `uniqueVertex <= 47`, `totalUnique = 199 <= 200`, `androidEntries == 49`), and `tests/renderer` (`68/68`) pass.
- [x] `R4`: `[spec0248]` confirms temporal convergence, sky invariance (`skyMaxDiff == 0`), zero anomalous brightening, and `Spec 0212` / `Spec 0214` / `Spec 0224` / `Spec 0228` / `Spec 0239` / `Spec 0246` / `Spec 0248` all pass under Fatal VVL.
- [x] `R5`: Windows Release Ninja (`1,149/1,149`, `ATLANTIS_PROFILING=ON`, `TRACY=OFF`, `0` warnings) and Android `arm64-v8a` (`178/178`: `libatlantis_runtime_host.a`, `libatlantis_runtime_android.so`, `libatlantis_runtime_capi.so`, NDK `29.0.14206865` Clang 21 `android-29`, `0` warnings) build cleanly; `tests/runtime -LE gpu` (`482/482`), `tests/image_regression` (`222/222`, 7 content-gated/provenance skips, **0 golden refreshes**), and all Deferred/AO/SSGI/TAA Fatal-VVL GPU tests pass (`106/109` in `tests/runtime -L gpu`; 3 failures `#518/#519/#523` are pre-existing `ATLANTIS_PROFILING=ON` `draw_calls` count assertions from PR #656 GPU instancing coalescing); official `--gate --applies` matched 8 files and `--gate --scene integrated_showcase_demo --json` completed `conformant: true`, `verdict: "incomparable"`, `exit_code: 5` (driver `2.0.424` vs committed baseline `2.0.416`; raw Deferred `--benchmark` `cpu_active_ms p50 = 0.1537 ms`, `gpu_busy_ms p50 = 0.5324 ms`, `gpu_span_ms p50 = 0.3043 ms`); official live 5-view Bistro delivery (`dEV = 0`, scale-matched `r = 2.50/2.74`, `0` badHDR) achieved `5V MAE 8.1733 → 7.3028 (−0.8705)`, `Int 6.6914 → 4.9340`, `shift1 5.0930 → 4.3063`, `AO_vs_U corr = 0.955–0.985`, visually verified and archived under `content/bistro-unity/Alignment/P5.34/`.

## Rollback Plan

Revert the implementation commit: `kDeferredExtendedPeakBudget` returns to `152 MiB`, Deferred AO budgets return to `12 / 22 MiB`, `AmbientOcclusionResources` reverts to half+full non-temporal targets using `ambient_occlusion.slang`, and `execution.cpp` reverts Guard 2 with zero asset, schema, or golden migration.
