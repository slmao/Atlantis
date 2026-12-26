# Plan 0321: Water Surface Screen-Space Reflections, IBL Sky Mirroring & Domain-Warped Ripples

- **Spec:** [Spec 0321](../specs/0321-water-surface-ssr-ibl-reflection-and-ripples.md)
- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Joint Human Review:** Human maintainer joint sign-off (2026-12-27); authorized implementation of Specs/Plans 0313–0315 and ADRs 0347–0349 on `feat/0313-0315-terrain-water-contact-shadows`

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement inline Screen-Space Reflections (SSR), prefiltered environment cubemap fallback, and distance-attenuated multi-octave domain-warped ripples in `water_surface.slang`, wired through `WaterSurfacesInput`, `WaterHost`, additive C ABI `v1.25` (`atlantis_rt_set_water_surfaces_v2`), and `Atlantis.Engine` per Spec 0321 and [ADR 0355](../adr/0355-water-surface-inline-ssr-cubemap-fallback-and-capi-v1-25.md).

## Milestones / Task Breakdown

1. **M1 — Renderer `WaterSurfaceGpuRecord` (`192 B`), Environment Binding & Shader Upgrade:**
   - Widen `WaterSurfaceGpuRecord` (`176 → 192 B`) with `reflectionParams`, define `kWaterSurfaceFlagHasEnvironment`, and pass optional `const EnvironmentLighting*` into `recordWaterSurfaces()` in `water_surfaces.h/.cpp` and `renderer.cpp`.
   - Update `shaders/water_surface/water_surface.slang` with `binding 3` `SamplerCube environmentSampler`, `reflectionParams`, 2-band domain-warped ripples, and `traceWaterSsr()` (24 linear + 5 binary steps, IGN jitter, near-plane clipping, surface-elevation guard, edge/distance fade, IBL cubemap fallback). Preserve exact legacy behavior when `reflectionStrength <= 0.0`.

2. **M2 — Runtime `WaterHost` & Lazy Fallback Cubemap:**
   - Extend `WaterSurfaceCommand` with reflection parameters and finite-range validation in `water_host.h/.cpp`.
   - Create a lazy `1×1×6` RGBA8 `TextureCube` (`24 B` VRAM) in `WaterHost::ensureBaseGpuResources()` as the VVL-safe fallback when no `EnvironmentLighting` is active, update `waterPipeline_` `sampledTextureBindingCount` from `2u` to `3u`, and release cleanly in `releaseGpuResources()`.
   - Verify live and capture parity across `runtime_application.cpp` and `frame_capture.cpp`.

3. **M3 — Additive C ABI `v1.25` & `Atlantis.Engine` C# SDK:**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` (`23u → 24u`), add `AtlantisWaterSurfaceV2` and `atlantis_rt_set_water_surfaces_v2()` while keeping `v1.15` `atlantis_rt_set_water_surfaces()` unchanged.
   - Extend `WaterSurface` in `WaterTypes.cs` with optional trailing reflection fields + `CreateRiverMirror` preset, add `NativeWaterSurfaceV2` / P/Invoke binding in `NativeTypes.cs` / `NativeMethods.cs`, and wire zero-alloc dispatch in `GameHost.cs`.

4. **M4 — Unit Tests, Fatal-VVL GPU Tests & Regression Verification:**
   - Update `water_host_tests.cpp`, `runtime_capi_tests.cpp`, `tests/vulkan_backend/water_surface_gpu_tests.cpp` (inverted overhead pillar reflection + riverbed rejection + cubemap fallback + legacy `reflectionStrength == 0` parity), and `Atlantis.Engine.Tests`.
   - Run full C++ & C# test suites, `shader_manifest_tests`, Fatal-VVL GPU tests, `image_regression`, and Android shader verification; update `docs/specs/README.md` on PR.

## Files / Modules Touched (expected)

- **Shaders (`shaders/`):**
  - `water_surface/water_surface.slang`
- **Renderer (`src/renderer/`):**
  - `include/atlantis/renderer/water_surfaces.h`
  - `src/water_surfaces.cpp`
  - `src/renderer.cpp`
- **Runtime (`src/runtime/`):**
  - `include/atlantis/runtime/water_host.h`
  - `src/water_host.cpp`
  - `capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`
  - `capi/src/runtime_capi.cpp`
- **C# SDK (`src/csharp/Atlantis.Engine/`):**
  - `WaterTypes.cs`
  - `Native/NativeTypes.cs`
  - `Native/NativeMethods.cs`
  - `GameHost.cs`
- **Tests (`tests/`):**
  - `runtime/water_host_tests.cpp`
  - `runtime/capi/runtime_capi_tests.cpp`
  - `vulkan_backend/water_surface_gpu_tests.cpp`
  - `csharp/Atlantis.Engine.Tests/Program.cs`
- **Docs (`docs/`):**
  - `docs/specs/README.md`, `docs/specs/0314-*.md`, `docs/plans/0314-*.md`, `docs/adr/0348-*.md`

## Sequencing & Dependencies

`M1 (Renderer + Shader) → M2 (WaterHost) → M3 (C ABI v1.25 + C# SDK) → M4 (Tests + Verification)`. Independent of Spec 0320 and Spec 0322 (note: if merged jointly with Spec 0322, coordinate `ATLANTIS_CAPI_VERSION_MINOR` cleanly).

## Verification Checklist

- [ ] Unit tests: `water_host_tests` (`192 B` packing, reflection validation, legacy defaults) and `runtime_capi_tests` (`v1.15` compat + `v1.25` `struct_size` validation) pass.
- [ ] Unit tests: `Atlantis.Engine.Tests` (`NativeWaterSurfaceV2` layout, `WaterSurface` defaults, `CreateRiverMirror`, `HeadlessWaterView`) pass.
- [ ] Unit tests: `shader_manifest_tests` passes with zero cap increase (Android group remains clean).
- [ ] Headless GPU tests: `water_surface_gpu_tests` confirms inverted reflection of overhead geometry, no submerged-bed false reflection, environment cubemap fallback, and legacy `reflectionStrength == 0` parity.
- [ ] Image regression tests: Existing `165/165` goldens pass unchanged.
- [ ] Vulkan Validation Layers clean: `VVL_HITS=0` with Fatal VVL across both environment-present and environment-absent water frames.

## Rollback Plan

Revert the PR commit(s). `v1.15` `AtlantisWaterSurface` callers are untouched; removing `atlantis_rt_set_water_surfaces_v2` and restoring `176 B` `WaterSurfaceGpuRecord` cleanly restores prior state.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas beyond standard Fatal-VVL, unit/GPU tests, and human PR review.
