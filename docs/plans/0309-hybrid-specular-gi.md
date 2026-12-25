# Plan 0309 — Hybrid Real-Time Specular GI: Screen-Space GGX Trace + ROMA-2Z Dual-Cascade Fallback (Wave 11)

- **Spec:** [Spec 0309](../specs/0309-hybrid-specular-gi.md)
- **ADR:** [ADR 0343](../adr/0343-hybrid-half-res-specular-gi-compute-trace-and-roma-fallback.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-25
- **Joint Human Review:** Approved (user, 2026-12-25; Q1/Q2 confirmed as recommended; renumbered `0306/0340 -> 0309/0343` on rebase onto `origin/main` `261cae15` after PRs #719–#721)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Wave 11 Hybrid Real-Time Specular GI (`SpecularGiMode::Hybrid`, default `Off`): half-resolution GGX VNDF screen-space tracing + ROMA-2Z Near `128³` / Far `64³` `WorldProbe` off-screen fallback + parallax-aware virtual-hit temporal reprojection + uncontaminated roughness/contact-hardening bilateral filter + energy-conserving full-resolution compose (`<= 30 MiB` @ 1080p, `0` RHI/Vulkan/RenderGraph/`resolve.slang`/Android changes, pure Vulkan 1.0 SPIR-V).

## Milestones / Task Breakdown

1. **M1 — Shared Specular GI Header & 3 Windows-Only Shaders (R2, R3, R4):**
   - Add `shaders/diffuse_gi/specular_gi_common.slang` (`SpecularGiParams` `256 B`, `uint2` RGB9E5+meta packing, Heitz GGX VNDF sampler, virtual-hit parallax reprojection).
   - Add `shaders/diffuse_gi/specular_gi_trace.comp.slang` (`16/16` compute bindings: roughness-adaptive SSR + Near `128³` O(4-word) ROMA-2Z bit-scan + Far `64³` continuation + parallax temporal reprojection).
   - Add `shaders/diffuse_gi/specular_gi_filter.comp.slang` (`5` compute bindings: `12×12` LDS-cached roughness/hitDist-adaptive `3×3` À-Trous bilateral filter writing uncontaminated `specFiltered`).
   - Add `shaders/diffuse_gi/specular_gi_compose.slang` (`deferred/specular_gi_compose` fragment-only reusing `ambient_occlusion/ao` vertex SPIR-V, `8` textures + `1` Frag RO SSBO `b10`, energy-conserving `specIbl` replacement + debug views).
   - Register in `shaders/CMakeLists.txt` and update `tests/shader_system/shader_manifest_tests.cpp` (`uniqueComputeSpirv <= 18`, graphics `V+F <= 229`, Android `63/0` unchanged); verify all `23/23` GI SPIR-Vs pass `spirv-val --target-env vulkan1.0` with pure `OpCapability Shader`.
2. **M2 — Renderer Resources, RenderGraph Passes & Runtime CLI Wiring (R1, R4):**
   - Add `SpecularGiMode`, `SpecularGiParamsGpu`, `SpecularComposePush`, `SpecularGiResources`, `DeferredSpecularGiInput`, and `estimateSpecularGiBudgetBytes()` in `src/renderer/include/atlantis/renderer/{diffuse_gi.h,deferred_frame.h,scene_render_pipeline.h}` and `src/renderer/src/{specular_gi.cpp,deferred_frame.cpp,scene_render_pipeline.cpp}` (plus `src/renderer/CMakeLists.txt`).
   - Schedule `specular_gi_trace` → `specular_gi_filter` → `specular_gi_compose` in `src/renderer/src/renderer.cpp` right after `DeferredResolve` (and before `ProjectedDecals`/`WaterSurfaces`/`TAA`), wiring `postResource` / `postColor` and `bloomResourceBase`.
   - Plumb `specularGiMode` through `BootstrapConfig`, `src/runtime/cli.{h,cpp}` (`--specular-gi off|hybrid`), `src/runtime/main.cpp`, `src/runtime/include/atlantis/runtime/runtime_application.h`, and `src/runtime/src/{runtime_application.cpp,frame_capture.cpp}`.
3. **M3 — Unit & Fatal-VVL GPU Test Suite (R5):**
   - Extend `tests/renderer/diffuse_gi_tests.cpp` (`SpecularGiParamsGpu` layout, VRAM budget `27.90 MiB <= 30 MiB`, `0 B` when Off) and `tests/runtime/cli_tests.cpp` (`--specular-gi` CLI validation).
   - Add `tests/vulkan_backend/specular_gi_gpu_tests.cpp` (registered in `tests/vulkan_backend/CMakeLists.txt`) testing SSR mirror reflection, off-screen ROMA-2Z fallback reflection, closed-room sky IBL occlusion, uniform furnace `< 2%`, black-field `<= 1e-4`, camera translation stability, `Legacy + SpecularGi::Hybrid` fallback, `0` NaN, and `0` VVL errors.
4. **M4 — Bistro 1080p Benchmark, P5.34 `bistro-unity` Visuals & Full Gates (R5):**
   - Run Bistro 1080p `build-prof` benchmark (`ProbeSurfel` vs. `ProbeSurfel + SpecularGI` & `Legacy + SpecularGI`, target `<= 1.35 ms`, `SpecOff` regression `<= +0.03 ms`).
   - Capture and visually inspect P5.34 `bistro-unity` Exterior (`01 Overlook`, `02 Vespa`, `03 Terrace`) and Interior (`04 Bar`, `05 Dining`) + `pbr_materials_showcase` with `SpecularGI` Off vs. Hybrid.
   - Run full gates: `shader_system`, `renderer`, `vulkan_backend -L gpu`, `runtime_capi`, `image_regression -L gpu` (`165/165`), Debug Fatal-VVL (`[diffuse_gi]` + `[specular_gi]`), and Android `arm64-v8a` (`atlantis_runtime_host` + `atlantis_runtime_capi`).

## Files / Modules Touched

| File / Module | Change | Maps to |
|---|---|---|
| `shaders/diffuse_gi/{specular_gi_common.slang,specular_gi_trace.comp.slang,specular_gi_filter.comp.slang,specular_gi_compose.slang}`, `shaders/CMakeLists.txt` | Half-res hybrid trace, LDS-cached roughness-adaptive filter, full-res energy-conserving compose (+2 compute, +1 frag SPIR-V) | R2, R3, R4 |
| `src/renderer/CMakeLists.txt`, `src/renderer/include/atlantis/renderer/{diffuse_gi.h,deferred_frame.h,scene_render_pipeline.h}`, `src/renderer/src/{specular_gi.cpp,deferred_frame.cpp,scene_render_pipeline.cpp,renderer.cpp}` | `SpecularGiMode`, `SpecularGiResources`, budget accounting, RenderGraph passes | R1, R4 |
| `src/runtime/include/atlantis/runtime/{bootstrap_config.h,runtime_application.h}`, `src/runtime/{cli.h,cli.cpp,main.cpp}`, `src/runtime/src/{runtime_application.cpp,frame_capture.cpp}` | `--specular-gi off|hybrid` CLI & `ViewEffectsSettings` plumbing | R1 |
| `tests/shader_system/shader_manifest_tests.cpp`, `tests/renderer/diffuse_gi_tests.cpp`, `tests/runtime/cli_tests.cpp`, `tests/vulkan_backend/{CMakeLists.txt,specular_gi_gpu_tests.cpp}` | Manifest ceilings (`<= 18` compute, `<= 229` graphics), budget/CLI unit tests, Fatal-VVL Specular GI GPU suite | R5 |

## Implementation Refinements (Recorded)

- **O(4-word) ROMA-2Z bit-scan inside `16/16` bindings (`specular_gi_trace`):** Moved `camera` view basis rows (`viewRow0..2`) into `SpecularGiParams` (`256 B`) and omitted `skyEnvCube` from trace (compose already falls back to prefiltered IBL when `confidence == 0`), freeing 2 bindings to bind `axes` (`b9`) + `romaWords` (`b11`) for exact O(4-word) `traceRomaAxis()` traversal (`~4×` faster than 128-step BOM-DDA with zero distance cutoff).
- **`12×12` LDS-cached `3×3` À-Trous filter (`specular_gi_filter`):** Replaced 25 global SSBO reads/thread with a `12×12` `groupshared` tile (`4.0 KiB`) + stride `1/2` contact-hardening bilateral kernel (`0.751 -> 0.244 ms` @ 1080p) while preserving uncontaminated `specHistory`.
- **Full-stack P5.34 VRAM admission (`scene_render_pipeline.cpp`):** Dedicated `kDeferredSpecularGiBudget` (`30 MiB`, actual `27.90 MiB` @ 1080p) grants opt-in headroom above `kDeferredExtendedPeakBudget` (`168 MiB`) only when `SpecularGiMode::Hybrid` is active so full `AO + TAA + ProbeSurfel + SpecularGI` runs on `bistro-unity` P5.34 while `SpecOff` retains the `168 MiB` cap untouched.
- **Additional CLI test file:** Added `tests/runtime/cli_tests.cpp` coverage for `--specular-gi` option parsing and `--render-path deferred` validation.

## Sequencing & Dependencies

`M1 (Shaders & Manifest)` → `M2 (Renderer, RenderGraph & Runtime CLI)` → `M3 (Unit & Fatal-VVL GPU Tests)` → `M4 (Bistro 1080p Benchmark, P5.34 Visuals & Full Gates)`. Rebased cleanly onto `origin/main` (`261cae15`).

## Verification Checklist

- [x] `R1`: `--specular-gi off|hybrid` validated in `atlantis_runtime` (`tests/runtime/cli_tests.cpp` `Spec 0309` passed; requires `--render-path deferred`); `Off` allocates `0 B` and executes `0` passes.
- [x] `R2`: `specular_gi_trace` runs in `16/16` compute bindings with `23/23` pure Vulkan 1.0 `OpCapability Shader` SPIR-Vs; SSR hits, off-screen ROMA-2Z fallback, Far continuation, and virtual-hit parallax reprojection pass Fatal-VVL GPU checks (`27,504` assertions in `specular_gi_gpu_tests.cpp`).
- [x] `R3`: `specular_gi_filter` (`12×12` LDS `3×3` À-Trous) keeps raw temporal history uncontaminated and preserves crisp low-roughness mirrors; `specular_gi_compose` (`8` textures, `1/4` Frag RO SSBO) passes furnace `< 2%`, black-field `<= 1e-4`, and closed-room sky-leak occlusion (`> 80%` reduction) checks.
- [x] `R4`: `SpecularGiResources` VRAM `29,253,888 B` (`27.90 MiB <= 30 MiB` @ 1080p; Bistro live `gross_bytes = 124.6 MiB < 168 MiB`); manifest ceilings (`uniqueComputeSpirv <= 18`, graphics `V+F <= 229`, `uniqueVertexSpirv <= 61`, Android `63/0`) pass (`shader_system` `59/59`, `renderer` `80/80`).
- [x] `R5`: Bistro 1080p `build-prof` (RX 7900 XT, `120` warmup / `240` measured frames): `Legacy + SpecHybrid` `0.672 ms` (`trace 0.328 + filter 0.177 + compose 0.166`), `ProbeSurfel + SpecHybrid` net post-resolve delta `+0.811 ms <= 1.35 ms` (`gpu_busy p50 10.077 -> 10.406 ms`, `+0.329 ms`; `DeferredResolve` `1.057 -> 1.057 ms` non-regressed); P5.34 `bistro-unity` 5-camera & `pbr_materials_showcase` visuals verified; Release (`vulkan_backend -L gpu 75/75`, `runtime/capi 9/9`), `image_regression -L gpu` (`165/165`), Debug Fatal-VVL (`[diffuse_gi]` `337,407` assertions / 7 cases, `0` VVL errors), and Android `arm64-v8a` (`atlantis_runtime_host` + `atlantis_runtime_capi`) all green.

## Rollback Plan

Revert the PR commit(s): Deferred rendering returns to IBL + Planar Reflection specular with zero impact on `Legacy`, `ProbeWorld`, `ProbeHybrid`, `ProbeSurfel`, C ABI, Editor, Android, or `165/165` goldens.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
