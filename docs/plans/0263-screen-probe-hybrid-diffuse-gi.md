# Plan 0263 — Screen Probe Tile Reconstruction and ProbeHybrid Diffuse GI

- **Spec:** [Spec 0263](../specs/0263-screen-probe-hybrid-diffuse-gi.md)
- **ADR:** [ADR 0300](../adr/0300-screen-probe-tile-reconstruction-and-probe-hybrid-diffuse-gi.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-21
- **Joint Human Review:** Approved (slmao, 2026-12-21; joint approval of Spec 0263 + Plan 0263 + ADR 0300 authorizing implementation)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement `16×16`-tile Screen Probe selection, `8`/`16`-ray ROMA tracing, temporal reprojection, and same-plane Hybrid Deferred composition under `DiffuseGiMode::ProbeHybrid` as specified in [Spec 0263](../specs/0263-screen-probe-hybrid-diffuse-gi.md) and [ADR 0300](../adr/0300-screen-probe-tile-reconstruction-and-probe-hybrid-diffuse-gi.md), verified end-to-end against [Spec 0257](../specs/0257-cornell-box-analytical-gi-reference-and-roma-geometry-oracle.md) under Fatal VVL.

## Milestones / Task Breakdown

1. **M1 — Screen Probe Shaders & Manifest Registration (R2, R3):**
   - Extend `shaders/diffuse_gi/roma_common.slang` with `ScreenProbeAnchorGpu` (`48 B`), `ScreenProbeParams` (`192 B`), and octahedral normal 16×2 pack/unpack.
   - Add `shaders/diffuse_gi/screen_probe_update.comp.slang` (`[numthreads(16, 1, 1)]`, tile anchor selection, `1.5h` normal-biased `8`/`16`-ray ROMA trace, FP32 shared-memory reduction, temporal reprojection + validation).
   - Extend `shaders/diffuse_gi/world_probe_compose.frag.slang` with `#if WORLD_PROBE_HYBRID` (`2×2` / `3×3` plane/normal/depth reconstruction + `ws/ww/wb` energy-conserving blend + diagnostic modes `3/4`).
   - Register `diffuse_gi/screen_probe_update`, `deferred/hybrid_probe_compose`, and `deferred/hybrid_probe_compose_ao` in `shaders/CMakeLists.txt` and update `tests/shader_system/shader_manifest_tests.cpp` ceilings (`uniqueCompute <= 4`, `uniqueVertex+Fragment <= 211`).
2. **M2 — Renderer `ProbeHybrid` Resources & RenderGraph Integration (R1, R2, R3, R4):**
   - Extend `src/renderer/include/atlantis/renderer/diffuse_gi.h` and `src/renderer/src/diffuse_gi.cpp` with `DiffuseGiMode::ProbeHybrid`, `ScreenProbeAnchorGpu` (`static_assert == 48`), `ScreenProbeParamsGpu`, optional Screen Probe resources inside `ProbeWorldGiResources` (zero allocation in `ProbeWorld` / `Legacy`), `prevViewProj` / camera-cut tracking, and budget enforcement under `kDeferredGiBudget = 26 MiB`.
   - Wire `screen_probe_update` compute pass + `bindings 12..13` on `world_probe_compose` in `src/renderer/src/renderer.cpp`, `deferred_frame.cpp`, and `scene_render_pipeline.cpp`.
   - Extend `tests/renderer/diffuse_gi_tests.cpp` with `ScreenProbeAnchorGpu` size and 1080p `ProbeHybrid` `< 26 MiB` budget tests.
3. **M3 — Runtime CLI Plumbing (R1):**
   - Add `probe-hybrid` option to `--diffuse-gi` in `src/runtime/cli.cpp` and unit tests in `tests/runtime/cli_tests.cpp`.
4. **M4 — Fatal-VVL GPU Hybrid Verification & Full Gates (R1–R4):**
   - Add `tests/vulkan_backend/screen_probe_hybrid_gpu_tests.cpp` verifying constant/black invariants, Cornell thin-partition contact/edge MAE improvement (`>= 15%` vs. `ProbeWorld`), off-screen stability (`< 5%`), camera-cut Screen reset (preserving World history), light-step convergence (`<= 8` frames to 90%), `8`-ray vs. `16`-ray, mode toggles, resize, and `26 MiB` budget refusal under Fatal VVL.
   - Run Windows Debug/Release builds, Android `arm64-v8a` build, full GPU suites (`vulkan_backend`, `image_regression`, `runtime`), and Bistro Legacy sanity check.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `shaders/diffuse_gi/{roma_common.slang,screen_probe_update.comp.slang,world_probe_compose.frag.slang}` | `ScreenProbeAnchorGpu` (`48 B`), tile anchor selection + 8/16-ray ROMA trace + temporal reprojection, Hybrid spatial reconstruction & confidence fusion | R2, R3 |
| `shaders/CMakeLists.txt`, `tests/shader_system/shader_manifest_tests.cpp` | Register 1 compute + 2 Deferred Hybrid fragment shaders; update ceilings (`uniqueCompute <= 4`, `uniqueVertex+Fragment <= 211`) | R1–R3 |
| `src/renderer/include/atlantis/renderer/diffuse_gi.h`, `src/renderer/src/{diffuse_gi.cpp,deferred_frame.cpp,renderer.cpp,scene_render_pipeline.cpp}` | `DiffuseGiMode::ProbeHybrid`, Screen Probe ping-pong buffers & pipelines under 26 MiB, `screen_probe_update` RenderGraph pass, `prevViewProj` / camera-cut handling | R1–R4 |
| `src/runtime/cli.cpp`, `tests/runtime/cli_tests.cpp` | Accept `--diffuse-gi probe-hybrid` and unit test | R1 |
| `tests/renderer/diffuse_gi_tests.cpp`, `tests/vulkan_backend/{screen_probe_hybrid_gpu_tests.cpp,CMakeLists.txt}` | CPU layout/budget tests and Fatal-VVL GPU Hybrid Cornell thin-partition, camera-cut, light-step, and stability suite | R1–R4 |

## Sequencing & Dependencies

`M1 (Shaders & Manifest)` → `M2 (Renderer & RenderGraph)` & `M3 (Runtime CLI)` → `M4 (Fatal-VVL GPU Hybrid Verification & Gates)`. Builds directly on merged [Spec 0260](../specs/0260-gpu-roma-and-world-probe-single-bounce-diffuse-gi.md).

## Verification Checklist

- [ ] `R1`: `Legacy` allocates `0 B`; `ProbeWorld` allocates `0 B` of Screen Probe resources; `ProbeHybrid` suppresses legacy SSGI and fits inside `kDeferredGiBudget = 26 MiB`; CLI `--diffuse-gi probe-hybrid` parses cleanly.
- [ ] `R2`: `screen_probe_update` builds clean Vulkan 1.0 SPIR-V (`0` `Int16`/`Float16` caps), selects real G-buffer surface pixels, traces `8`/`16` ROMA rays, passes constant-field (`< 1%` FP16) & black-field (`0.0`, `0` NaN/Inf) invariants, and resets Screen history on camera cuts without discarding World history.
- [ ] `R3`: Cornell thin-partition (`2h`) contact/edge linear MAE improves by `>= 15%` under `ProbeHybrid` vs. `ProbeWorld` without inflating total brightness; `CamOffscreenRed` stays stable (`< 5%`); light-step reaches `>= 90%` within `<= 8` frames.
- [ ] `R4`: Mode switches (`Legacy ↔ ProbeWorld ↔ ProbeHybrid`), resize, `BudgetExceeded` refusal, Windows Debug/Release, Android `arm64-v8a`, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, and `tests/image_regression` (`163/163`, `0` pixel diffs) all pass cleanly under Fatal VVL.

## Rollback Plan

Revert the PR commit(s): `DiffuseGiMode::Legacy` remains default, `ProbeWorld` stays unchanged, all new shaders/buffers are strictly additive, and no asset/schema/golden is altered.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none — all applicable unit, Fatal-VVL GPU, Android cross-compile, image regression, and `--gate` checks apply.
