# Plan 0274 — Projected Ground Decals (RenderGraph Decal Pass, C ABI v1.13, and `IDecalView`)

- **Spec:** [Spec 0274](../specs/0274-projected-ground-decals.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** slmao, 2026-12-22, joint Spec 0274 + Plan 0274 + ADR 0311 approval authorizing implementation through verification and PR (originally drafted as Spec 0271 / Plan 0271 / ADR 0308; renumbered to 0274 / 0274 / 0311 on merge with `main`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement hardware-instanced, depth-projected ground decals across RHI/Vulkan (`CullMode::Front`), Slang shaders (`projected_decal.slang`), `Atlantis Renderer` (`projected_decals` RenderGraph pass on both Forward and Deferred paths), `Atlantis Runtime` (`DecalHost` + live/capture integration), additive C ABI v1.13, and managed `Atlantis.Engine` (`IDecalView`), then verify end-to-end with unit tests, Fatal-VVL GPU tests, existing goldens/Bistro gate, and `Tidefront V0.4 Ebbtide Harbor`.

## Milestones / Task Breakdown

1. **M1 — RHI `CullMode::Front` & Slang Shader Build Plumbing ([Spec 0274 R1](../specs/0274-projected-ground-decals.md#functional)):**
   - Add `CullMode::Front` in `rhi::CullMode` and map to `VK_CULL_MODE_FRONT_BIT` in `VulkanDevice::createPipeline()`.
   - Forward optional `VERTEX_STORAGE_BUFFER` and `FRAGMENT_STORAGE_BUFFER_COUNT` in `atlantis_add_slang_shader_pair` and `atlantis_declare_base_shader`.
   - Author `shaders/projected_decal/projected_decal.slang` and register logical ID `"projected_decal"` (`runtime` group) in `shaders/CMakeLists.txt`; verify clean `slangc` + `spirv-val` + reflection contract build.

2. **M2 — Renderer `ProjectedDecalsInput` & RenderGraph Pass ([Spec 0274 R2, R3](../specs/0274-projected-ground-decals.md#functional), [ADR 0311 D1–D2](../adr/0311-projected-ground-decals-rendergraph-pass-and-capi-v1-13.md#decision)):**
   - Add `src/renderer/include/atlantis/renderer/projected_decals.h` and `src/renderer/src/projected_decals.cpp` (normative `DecalGpuRecord` / `ProjectedDecalPushConstants` `static_assert` layouts, unit cube vertex/index helpers, and pass recording helper).
   - Extend `FrameRenderParams` with `const ProjectedDecalsInput* projectedDecals = nullptr;`.
   - Insert `projected_decals` into `Renderer::drawFrame()` strictly after `DeferredResolve` (Deferred) or opaque-only `draw` (Forward) and strictly before `TAA`, `DoF`, `DeferredBlend` / `decal_blended_composite`, `Bloom`, and `output_transform`.
   - Wire `SceneRenderPipeline` helper/accessor for `inverseRelativeProjection` and exact-load HDR copy pipeline reuse (`temporal_antialiasing/composite` `SpecId 0 = 1`), preserving zero-cost bypass when `projectedDecals == nullptr`.
   - Verify `tests/renderer/module_boundary_tests.cpp` and `tests/renderer/scene_render_pipeline_tests.cpp`.

3. **M3 — Headless Vulkan GPU Verification of Decal Rendering ([Spec 0274 R1–R3](../specs/0274-projected-ground-decals.md#testing--verification-plan)):**
   - Add `tests/vulkan_backend/projected_decal_gpu_tests.cpp` testing Forward & Deferred sloped ground projection, sky exclusion, `normalFadeMin` vertical-wall rejection, camera-inside-OBB (`CullMode::Front`), transparent water compositing *over* decals, `Additive` instanced batching, RGBA8 sRGB textured quad projection, and zero-decal bit-identical output under Fatal-VVL (`VVL_HITS=0`).

4. **M4 — Runtime `DecalHost`, Live View & Capture Integration ([Spec 0274 R4](../specs/0274-projected-ground-decals.md#functional), [ADR 0311 D3](../adr/0311-projected-ground-decals-rendergraph-pass-and-capi-v1-13.md#decision)):**
   - Implement `DecalHost` (`src/runtime/include/atlantis/runtime/decal_host.h`, `src/runtime/src/decal_host.cpp`) with generational RGBA8 sRGB texture registry, atomic command validation, pure-CPU OBB matrix/inverse + frustum culling + `(sortOrder, blendMode, textureHandle)` batch coalescing, and lazy GPU resource creation (including Forward sampleable-depth upgrade only on first non-empty decal frame).
   - Integrate `DecalHost` into `RuntimeApplication` (`runFrame()`, resize/shutdown cleanup) and `frame_capture.cpp` (`CaptureFramePng` parity).
   - Add pure-CPU `tests/runtime/decal_host_tests.cpp`.

5. **M5 — Additive C ABI v1.13 & Managed `Atlantis.Engine` `IDecalView` ([Spec 0274 R5, R6](../specs/0274-projected-ground-decals.md#functional), [ADR 0311 D4–D5](../adr/0311-projected-ground-decals-rendergraph-pass-and-capi-v1-13.md#decision)):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` (`12u → 13u`) and add C11 decal structs + 3 exports (`atlantis_rt_decal_upload_texture_rgba8`, `atlantis_rt_decal_release_texture`, `atlantis_rt_set_projected_decals`) in `atlantis_runtime_capi.h` / `runtime_capi.cpp`.
   - Add `src/csharp/Atlantis.Engine/DecalTypes.cs`, update `Interfaces.cs` (`IGameContext.Decals`), `Native/NativeTypes.cs`, `Native/NativeMethods.cs`, `Native/NativeRuntimeBridge.cs`, and `GameHost.cs` (`LiveDecalView`, `0 B` steady-state managed allocation).
   - Extend `tests/runtime/capi/capi_header_c11_test.c`, `tests/runtime/capi/runtime_capi_tests.cpp`, and `tests/csharp/Atlantis.Engine.Tests/Program.cs`.

6. **M6 — Full Verification Gate, SDK Restage & Downstream `Tidefront V0.4` Check ([Spec 0274 Testing Plan](../specs/0274-projected-ground-decals.md#testing--verification-plan)):**
   - Run full Debug/Release unit & Vulkan GPU test suites, `tests/image_regression/` goldens (zero regeneration), Release Bistro `--gate --applies` / `--gate --json`, and `dotnet test` for `Atlantis.Engine.Tests`.
   - Verify Android CMake/build compatibility (no Windows-only leaks in shared decal code).
   - Restage `atlantis-sdk-win-x64` and validate terrain-conforming tactical decals (5 Control Zone rings, selection/order rings, submerged-at-high-tide South Ford strip, blast craters) in `D:\Tidefront` (outside `D:\Atlantis` repo) with `VVL_HITS=0` and `GC=(0,0,0)`.

## Files / Modules Touched (expected)

- **RHI & Vulkan Backend:**
  - `src/rhi/include/atlantis/rhi/types.h` (`CullMode::Front`)
  - `src/vulkan_backend/src/vulkan_device.cpp` (`VK_CULL_MODE_FRONT_BIT`)
- **Shaders & Shader System CMake:**
  - `src/shader_system/CMakeLists.txt` (forward `VERTEX_STORAGE_BUFFER` in `atlantis_add_slang_shader_pair`)
  - `shaders/CMakeLists.txt` (forward storage buffer options in `atlantis_declare_base_shader`; register `"projected_decal"`)
  - `shaders/projected_decal/projected_decal.slang` (new)
- **Renderer (`Core + RHI + RenderGraph` only):**
  - `src/renderer/CMakeLists.txt`
  - `src/renderer/include/atlantis/renderer/projected_decals.h` (new)
  - `src/renderer/src/projected_decals.cpp` (new)
  - `src/renderer/include/atlantis/renderer/renderer.h` (`FrameRenderParams::projectedDecals`)
  - `src/renderer/src/renderer.cpp` (`projected_decals` + Forward `decal_blended_composite` RenderGraph passes)
  - `src/renderer/include/atlantis/renderer/scene_render_pipeline.h`
  - `src/renderer/src/scene_render_pipeline.cpp`
- **Runtime & C ABI v1.13:**
  - `src/runtime/CMakeLists.txt`
  - `src/runtime/include/atlantis/runtime/decal_host.h` (new)
  - `src/runtime/src/decal_host.cpp` (new)
  - `src/runtime/include/atlantis/runtime/runtime_application.h`
  - `src/runtime/src/runtime_application.cpp`
  - `src/runtime/src/frame_capture.cpp`
  - `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`
  - `src/runtime/capi/src/runtime_capi.cpp`
- **Managed C# `Atlantis.Engine`:**
  - `src/csharp/Atlantis.Engine/DecalTypes.cs` (new)
  - `src/csharp/Atlantis.Engine/Interfaces.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeTypes.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeMethods.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`
  - `src/csharp/Atlantis.Engine/GameHost.cs`
- **Tests:**
  - `tests/vulkan_backend/CMakeLists.txt`
  - `tests/vulkan_backend/projected_decal_gpu_tests.cpp` (new)
  - `tests/runtime/CMakeLists.txt`
  - `tests/runtime/decal_host_tests.cpp` (new)
  - `tests/runtime/capi/capi_header_c11_test.c`
  - `tests/runtime/capi/runtime_capi_tests.cpp`
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`
- **Docs (approval & registry updates on merge):**
  - `docs/specs/0274-projected-ground-decals.md`
  - `docs/plans/0274-projected-ground-decals.md`
  - `docs/adr/0311-projected-ground-decals-rendergraph-pass-and-capi-v1-13.md`
  - `docs/specs/README.md`

## Sequencing & Dependencies

- **M1 before M2:** `CullMode::Front` and the compiled `"projected_decal"` SPIR-V shader must exist before `Renderer` / `SceneRenderPipeline` can create decal pipelines.
- **M2 before M3 & M4:** `ProjectedDecalsInput` and `Renderer::drawFrame()`'s RenderGraph pass contract must stabilize before writing GPU tests (M3) and `DecalHost` (M4).
- **M4 before M5:** `DecalHost` owns the texture registry and atomic submission semantics wrapped by C ABI v1.13 and `LiveDecalView`.
- **M5 before M6:** Downstream SDK staging and `Tidefront V0.4` verification require the C ABI v1.13 DLL and compiled `Atlantis.Engine` assembly.

## Verification Checklist

- [ ] Unit tests: `decal_host_tests` (texture registry, validation, OBB matrix/inverse, frustum cull, batch coalescing), `module_boundary_tests`, `scene_render_pipeline_tests`, `runtime_capi_tests`, `capi_header_c11_test`, and `Atlantis.Engine.Tests` (`HeadlessDecalView` + `IGameContext.Decals`).
- [ ] Headless integration tests: `projected_decal_gpu_tests` covering Forward & Deferred terrain projection, sky discard, vertical-wall slope rejection, camera-inside-OBB (`CullMode::Front`), transparent water compositing over decals, `Additive` instanced batching, RGBA8 sRGB textured decals, and zero-decal identity.
- [ ] Image regression tests: all existing `tests/image_regression/` suites pass with zero golden regeneration.
- [ ] Vulkan Validation Layers clean: Fatal VVL (`VVL_HITS=0`) across `projected_decal_gpu_tests`, existing GPU suites, and live `Tidefront V0.4`.
- [ ] Performance contract gate: Release Bistro `--gate --applies` and `--gate --json` pass with zero extra draws/VRAM when decals are unused.
- [ ] Downstream validation: `Tidefront V0.4 Ebbtide Harbor` adopts `context.Decals` with `VVL_HITS=0`, `GC=(0,0,0)`, and Release frame time within budget.

## Rollback Plan

Every change is strictly additive behind `FrameRenderParams::projectedDecals == nullptr` and C ABI v1.13 (`atlantis_rt_decal_*` / `atlantis_rt_set_projected_decals`). Reverting the PR cleanly removes the new shader, `DecalHost`, `projected_decals` pass, `CullMode::Front`, and C ABI v1.13 / `IDecalView` surface with zero impact on cooked assets (`.amesh`/`.amat`/`.atex`/`.ascene`), existing goldens, or C ABI v1.12 callers.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas; all existing gates (Fatal VVL, image regression, Release Bistro performance gate, C11 header check, `Atlantis.Engine.Tests`, and human PR review/merge) remain binding.
