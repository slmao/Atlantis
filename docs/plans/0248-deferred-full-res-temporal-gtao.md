# Plan 0248 — Deferred Full-Resolution Temporal GTAO

- **Status:** Draft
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

- [ ] `R1`: `tests/render_graph` passes including new cross-frame `ShaderRead` sampleable `RenderTarget` history test and all rejection guards.
- [ ] `R2`: `[spec0248]` Fatal-VVL GPU test confirms live 3-target vs isolated 2-target allocation, `Main <= 27 MiB` / `Filtered <= 38 MiB`, atomic budget refusal, history invalidation on camera cut / scene reload / `radius` edit / AO disable, and cold-capture isolation (`historyValid == 0`, live history unchanged).
- [ ] `R3`: `static_assert(sizeof(DeferredAmbientOcclusionConstants) == 128)`, Windows & Android shaders compile cleanly through `spirv-val`, `tests/shader_system` passes (`uniqueVertex <= 47`, `totalUnique <= 200`, `androidEntries == 49`), and `tests/renderer` passes.
- [ ] `R4`: `[spec0248]` confirms G-Buffer normal responsiveness, 16-step temporal convergence, sky invariance (`vis == 255`), and `Spec 0212` / `Spec 0214` / `Spec 0224` / `Spec 0228` / `Spec 0246` pass under Fatal VVL.
- [ ] `R5`: Windows Release Ninja & Android `arm64-v8a` build cleanly with `0` warnings; `tests/runtime -LE gpu`, `tests/runtime -L gpu` (Fatal VVL), and `tests/image_regression` (`0` golden refreshes) pass; official `--gate --applies` + `--gate --scene integrated_showcase_demo --json` executed; live 5-view Bistro delivery (`dEV = 0`, `0` badHDR) visually verified and archived.

## Rollback Plan

Revert the implementation commit: `kDeferredExtendedPeakBudget` returns to `152 MiB`, Deferred AO budgets return to `12 / 22 MiB`, `AmbientOcclusionResources` reverts to half+full non-temporal targets using `ambient_occlusion.slang`, and `execution.cpp` reverts Guard 2 with zero asset, schema, or golden migration.
