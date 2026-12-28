# Plan 0349: Lightweight Froxel Volumetric Fog & Light Beams Coupled with WorldProbe GI & Shadows (Wave 16B)

- **Status:** Approved
- **Spec:** [Spec 0349](../specs/0349-froxel-volumetric-fog-and-light-beams.md)
- **ADR:** [ADR 0383](../adr/0383-ssbo-froxel-volumetric-fog-gi-coupling-and-inplace-compose.md)
- **Joint Human Review:** Approved (owner, 2026-12-29; joint sign-off authorizing implementation through verification and review-ready PR)
- **Branch:** `spec/0349-froxel-volumetric-fog-and-light-beams`

## Ordered Task Breakdown

### Task 1 — Volumetric Fog Shaders & Manifest Budget (`shaders/`)
- **Files:**
  - `shaders/volumetric_fog/volumetric_fog_common.slang` (new — shared `VolumetricFogParams` 256 B GPU struct, exponential Z-slicing helpers, `phaseHG`, `packHalf2`/`unpackHalf2` froxel helpers, trilinear SSBO sampling)
  - `shaders/volumetric_fog/volumetric_fog_inject.comp.slang` (new — directional CSM shadows + HG phase + 64 Point/Spot beams + local point shadow atlas + 16 Area lights + dual-cascade `WorldProbe` GI + temporal reprojection with IGN sub-froxel jitter)
  - `shaders/volumetric_fog/volumetric_fog_integrate.comp.slang` (new — front-to-back analytical Frostbite Beer-Lambert slice integration)
  - `shaders/volumetric_fog/volumetric_fog_compose.slang` (new — fullscreen depth-aware trilinear SSBO lookup outputting `float4(inscatter, 1.0 - transmittance)` for `PremultipliedAlpha` in-place compose)
  - `shaders/CMakeLists.txt` (declare `volumetric_fog/inject`, `volumetric_fog/integrate`, `volumetric_fog/compose` reusing `VERTEX_ID ambient_occlusion/ao`; groups `windows_compute runtime` / `windows_deferred runtime`, NOT `android`)
  - `tests/shader_system/shader_manifest_tests.cpp` (update budgets: `VS <= 66`, `VS+FS <= 274`, `CS <= 21`, Android `88/3` unchanged; assert new compute & fragment IDs)

### Task 2 — Renderer Froxel Host, RenderGraph Passes & Pipeline Wiring (`src/renderer/`)
- **Files:**
  - `src/renderer/include/atlantis/renderer/volumetric_fog.h` (new — `ViewVolumetricFogSettings`, `VolumetricFogParamsGpu`, `VolumetricFogComposePush`, `VolumetricFogRenderInput`, `VolumetricFogResources`, `kVolumetricFogBudget = 16 MiB`)
  - `src/renderer/src/volumetric_fog.cpp` (new — adaptive `8`-aligned grid sizing, lazy SSBO/pipeline creation & resize, temporal history tracking + camera-cut invalidation, GPU params upload)
  - `src/renderer/CMakeLists.txt` (add `src/volumetric_fog.cpp`)
  - `src/renderer/include/atlantis/renderer/renderer.h` (`FrameRenderParams::volumetricFog` optional pointer)
  - `src/renderer/src/renderer.cpp` (declare `volumetric_fog_inject` -> `volumetric_fog_integrate` -> `volumetric_fog_compose` in RenderGraph after water/decals/opaque and before TAA/DoF/Bloom/OutputTransform using `AttachmentLoad::Load` + `PremultipliedAlpha` in-place handoff; bind CSM shadow, local shadow, `WorldProbe` buffers or dummy fallbacks)
  - `src/renderer/include/atlantis/renderer/scene_render_pipeline.h` & `src/renderer/src/scene_render_pipeline.cpp` (add `ViewVolumetricFogSettings` to `ViewEffects`, own live & capture `VolumetricFogResources`, force sampleable depth when active, preserve `0 B` VRAM & `0` passes when disabled, isolate capture views from mutating live temporal history)

### Task 3 — Runtime Host, C ABI `v1.36` & `Atlantis.Engine` (`src/runtime/`, `src/csharp/`)
- **Files:**
  - `src/runtime/include/atlantis/runtime/light_host.h` & `src/runtime/src/light_host.cpp` (`VolumetricFogSettings`, `validateVolumetricFog()`, `setVolumetricFog()`, `clearVolumetricFog()`, `volumetricFog()`, `hasVolumetricFog()`)
  - `src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/runtime_application.cpp`, `src/runtime/src/frame_capture.cpp` (methods `setVolumetricFog`/`clearVolumetricFog`, wire into `ViewEffects` for both live frames and captures, include active volumetric fog in `temporalContent` digest)
  - `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h` (`ATLANTIS_CAPI_VERSION_MINOR = 36u`, `AtlantisVolumetricFogV1`, `atlantis_rt_set_volumetric_fog`, `atlantis_rt_clear_volumetric_fog`)
  - `src/runtime/capi/src/runtime_capi.cpp` (implement C ABI validation & forwarding)
  - `src/csharp/Atlantis.Engine/LightTypes.cs`, `GameHost.cs`, `Native/NativeTypes.cs`, `Native/NativeMethods.cs`, `Native/NativeBridge.cs` (`VolumetricFogSettings`, `ILightingService.SetVolumetricFog/ClearVolumetricFog`, `GameHost`, P/Invoke, `NullLightingService`/`RecordingLightingService`)

### Task 4 — Unit, GPU Fatal-VVL, C ABI, C# Engine & Bistro Benchmark Tests
- **Files:**
  - `tests/runtime/light_host_tests.cpp` (`VolumetricFogSettings` domain validation & clear behavior)
  - `tests/runtime/capi/runtime_capi_tests.cpp` (update ABI minor check to `36u`, C ABI argument validation, live headless `[spec0349]` Deferred + Forward + Fatal-VVL physical tests: zero-density identity, sun CSM shadow god-ray occlusion & HG anisotropy, Spot/Area volumetric beam response, `WorldProbe` GI tint coupling, capture isolation)
  - `tests/vulkan_backend/` (dedicated GPU test if needed, or covered directly in `runtime_capi_tests` + `vulkan_backend` regression)
  - `tests/csharp/Atlantis.Engine.Tests/` (unit tests for `VolumetricFogSettings`, `RecordingLightingService`, and native struct layout)

## Verification Checklist

- [ ] `atlantis_shader_system_tests` (`VS <= 66`, `VS+FS <= 274`, `CS <= 21`, Android `88/3`, SPIR-V `spirv-val` clean) — R1
- [ ] `atlantis_runtime_tests` (`[light_host]`), `Atlantis.Engine.Tests` (`0` warnings / `0` errors) — R3
- [ ] `tests/runtime/capi` (Release & Debug `ATLANTIS_VVL_FATAL=1`, `0` VVL errors, `[spec0349]` physical tests on Deferred & Forward) — R2, R3, R4
- [ ] `tests/vulkan_backend -L gpu` & `tests/image_regression` (`0` golden regressions) — R4
- [ ] `build-android` (`arm64-v8a` Clang `-Wall -Wextra -Werror`, `0` warnings / `0` errors) — R4
- [ ] Bistro `1920x1080` Deferred High (`build-prof`): Off zero-regression & On GPU cost `<= 0.75 ms` — R4
- [ ] GitHub Actions Linux Headless CI (`5/5` green: GCC 13 + `lavapipe` + Fatal VVL + Tier 3 SDK + Docs Hygiene) — R4
