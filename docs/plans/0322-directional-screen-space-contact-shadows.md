# Plan 0322: Directional Screen-Space Contact Shadows

- **Spec:** [Spec 0322](../specs/0322-directional-screen-space-contact-shadows.md)
- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Joint Human Review:** Human maintainer joint sign-off (2026-12-27); authorized implementation of Specs/Plans 0313–0315 and ADRs 0347–0349 on `feat/0313-0315-terrain-water-contact-shadows` (shares additive C ABI `v1.25` with Spec 0321)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement inline full-resolution Directional Screen-Space Contact Shadows in `DeferredResolve` (`shaders/deferred_opaque_probe/resolve.slang`) with `0 B` VRAM overhead, wired through `DeferredFrameConstants`, `ViewEffectsSettings`, `DynamicLightHost`, additive C ABI `atlantis_rt_set_contact_shadows`, and `Atlantis.Engine.ILightView` per Spec 0322 and [ADR 0356](../adr/0356-deferred-resolve-inline-contact-shadows-and-capi-v1-25.md).

## Milestones / Task Breakdown

1. **M1 — `DeferredFrameConstants` (`96 B`) & `resolve.slang` Contact Shadow Trace:**
   - Append `std::array<float, 4> contactShadowParams{0.0f, 0.8f, 0.25f, 0.012f}` to `DeferredFrameConstants` in `deferred_frame.h` (`static_assert(sizeof == 96)`).
   - Mirror `float4 contactShadowParams` in `ResolvePush` inside `shaders/deferred_opaque_probe/resolve.slang` and implement `evaluateContactShadow()` (12-step IGN screen-space depth march toward `-camera.directionalLights[0].direction`, distance-adaptive length & thickness, normal bias, near-plane clipping, ray-tail & viewport-edge fade, bypassed cleanly when `contactShadowParams.x <= 0.0`).
   - Verify all `deferred/resolve_*` and `deferred/resolve_gi_*` pipelines pass `sizeof(DeferredFrameConstants)` for `pushConstantSizeBytes`.

2. **M2 — Renderer `ViewEffectsSettings` & Runtime `DynamicLightHost` Wiring:**
   - Add `ViewContactShadowSettings` to `ViewEffectsSettings` in `scene_render_pipeline.h` and write `contactShadowParams` into `out.deferredConstants` in `scene_render_pipeline.cpp` (live) and `frame_capture.cpp` (captures).
   - Add `ContactShadowSettings` storage + validation (`validateContactShadows`, `setContactShadows`, `clearContactShadows`) to `DynamicLightHost` (`light_host.h/.cpp`), reset cleanly in `clearAll()`, and apply onto `ViewEffectsSettings` in `runtime_application.cpp` and `frame_capture.cpp`.

3. **M3 — Additive C ABI (`v1.25`) & `Atlantis.Engine` C# SDK:**
   - Add `AtlantisContactShadowSettings` and `atlantis_rt_set_contact_shadows()` in `atlantis_runtime_capi.h` and `runtime_capi.cpp`, bumping `ATLANTIS_CAPI_VERSION_MINOR` (`24u → 25u`, or shared `24u` if merged jointly with Spec 0321).
   - Add `ContactShadowSettings` (with `Off` and `TacticalOutdoor` presets) and additive `ILightView` default methods in `LightTypes.cs`, `NativeContactShadowSettings` / P/Invoke in `NativeTypes.cs` / `NativeMethods.cs`, and forwarding in `GameHost.cs`.

4. **M4 — Unit Tests, Fatal-VVL GPU Tests & Verification:**
   - Add unit tests in `light_host_tests.cpp`, `runtime_capi_tests.cpp`, and `Atlantis.Engine.Tests`.
   - Add `tests/vulkan_backend/contact_shadow_gpu_tests.cpp` verifying contact darkening behind a grounded sunlit occluder, zero self-shadowing on open flat ground, bit-identical off-mode (`strength == 0.0`), and `VVL_HITS=0`.
   - Run full C++ & C# test suites, `shader_manifest_tests`, Fatal-VVL GPU tests, and `image_regression`; update `docs/specs/README.md` on PR.

## Files / Modules Touched (expected)

- **Shaders (`shaders/`):**
  - `deferred_opaque_probe/resolve.slang`
- **Renderer (`src/renderer/`):**
  - `include/atlantis/renderer/deferred_frame.h`
  - `include/atlantis/renderer/scene_render_pipeline.h`
  - `src/scene_render_pipeline.cpp`
  - `src/deferred_frame.cpp` (verify `pushConstantSizeBytes` / resolve pipeline creation)
  - `src/diffuse_gi_probe_world.cpp` (verify `resolve_gi` pipeline `pushConstantSizeBytes` if separate)
- **Runtime (`src/runtime/`):**
  - `include/atlantis/runtime/light_host.h`
  - `src/light_host.cpp`
  - `src/runtime_application.cpp`
  - `src/frame_capture.cpp`
  - `capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`
  - `capi/src/runtime_capi.cpp`
- **C# SDK (`src/csharp/Atlantis.Engine/`):**
  - `LightTypes.cs`
  - `Native/NativeTypes.cs`
  - `Native/NativeMethods.cs`
  - `GameHost.cs`
- **Tests (`tests/`):**
  - `runtime/light_host_tests.cpp`
  - `runtime/capi/runtime_capi_tests.cpp`
  - `vulkan_backend/contact_shadow_gpu_tests.cpp` (new) + `tests/vulkan_backend/CMakeLists.txt`
  - `csharp/Atlantis.Engine.Tests/Program.cs`
- **Docs (`docs/`):**
  - `docs/specs/README.md`, `docs/specs/0315-*.md`, `docs/plans/0315-*.md`, `docs/adr/0349-*.md`

## Sequencing & Dependencies

`M1 (Shader + DeferredFrameConstants) → M2 (Renderer + Runtime) → M3 (C ABI + C# SDK) → M4 (Tests + Verification)`. Independent of Spec 0320 and Spec 0321; when combined with Spec 0320, terrain meshes written to the Deferred G-Buffer automatically receive directional contact shadows beneath props and foliage.

## Verification Checklist

- [ ] Unit tests: `DeferredFrameConstants` (`96 B`), `light_host_tests` (validation/reset), and `runtime_capi_tests` (`atlantis_rt_set_contact_shadows`) pass.
- [ ] Unit tests: `Atlantis.Engine.Tests` (`NativeContactShadowSettings` layout, `TacticalOutdoor`, `HeadlessLightView`) pass.
- [ ] Unit tests: `shader_manifest_tests` passes with zero cap change and Android group unchanged.
- [ ] Headless GPU tests: `contact_shadow_gpu_tests` passes (contact darkening verified, zero open-ground self-shadowing, `strength == 0.0` baseline match).
- [ ] Image regression tests: Existing `165/165` goldens pass bit-identically.
- [ ] Vulkan Validation Layers clean: `VVL_HITS=0` with Fatal VVL.

## Rollback Plan

Revert the PR commit(s). Contact shadows default to Off (`strength == 0.0`) and add zero RenderGraph passes, VRAM targets, or shader entries, so rollback is completely clean.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas beyond standard Fatal-VVL, unit/GPU tests, and human PR review.
