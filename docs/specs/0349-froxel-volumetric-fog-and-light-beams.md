# Spec 0349: Lightweight Froxel Volumetric Fog & Light Beams Coupled with WorldProbe GI & Shadows (Wave 16B)

- **Status:** Approved
- **Date:** 2026-12-28
- **Author:** AI Agent
- **Joint Human Review:** Approved (owner, 2026-12-29; joint Spec 0349 + ADR 0383 + Plan 0349 sign-off authorizing implementation through verification and review-ready PR)
- **Related:** [ADR 0383](../adr/0383-ssbo-froxel-volumetric-fog-gi-coupling-and-inplace-compose.md), [Plan 0349](../plans/0349-froxel-volumetric-fog-and-light-beams.md), [Spec 0260](0260-gpu-roma-and-world-probe-single-bounce-diffuse-gi.md), [Spec 0330](0330-render-graph-hdr-memory-aliasing-and-inplace-load.md), [Spec 0342](0342-area-lights-emissive-cards-and-surfel-bent-normal.md), [Spec 0343](0343-filmic-tonemap-color-grading-and-aerial-fog.md), [Spec 0346](0346-scene-area-lights-emissive-authoring.md)

## Problem

Atlantis currently supports analytical height fog ([Spec 0043](0043-height-fog.md)), dual-lobe Mie sun in-scattering ([Spec 0343](0343-filmic-tonemap-color-grading-and-aerial-fog.md)), and surface-endpoint `WorldProbe` fog-color modulation ([Spec 0336](0336-foliage-vfx-and-fog-worldprobe-gi.md)). Analytical fog cannot produce 3D volumetric shadowing (sun god-rays occluded by geometry), local volumetric light cones/beams (Spot, Point, and Area lights), or heterogeneous GI-lit scattering along view rays passing between lit and shadowed rooms.

## Goals

1. **Pure Vulkan 1.0 Compute Froxel Pipeline:** Implement an opt-in 3-pass RenderGraph Froxel volumetric fog system (`volumetric_fog_inject` CS -> `volumetric_fog_integrate` CS -> `volumetric_fog_compose` FS) using flat DeviceLocal SSBOs (`uint2` packed IEEE-754 `fp16x4`) with **zero RHI, Vulkan Backend, or RenderGraph changes** and **zero 3D-texture / Float16 / Int16 SPIR-V extensions**.
2. **Full Lighting & GI Coupling:** Couple every Froxel cell with:
   - Directional sun scattering + 4-cascade CSM directional shadow visibility (`computeShadowFactorNoDeriv`) + energy-conserving Henyey-Greenstein phase function (volumetric god-rays).
   - Local Point & Spot light volumetric beams (`pointLights[64]` + `spotCones[64]`) + local 6-face point shadow atlas visibility.
   - Local rectangular Area Lights (up to `16` direct lights from `WorldProbeParams` slots `[2..7]`, Wave 15B / 16A).
   - Dual-cascade `WorldProbe` volumetric GI (`evaluateWorldProbeVolumetricDualCascade`) with automatic fallback to `camera.irradianceSh` when GI is `Off`.
3. **Temporal Stability & In-Place Zero-HDR-VRAM Composition:** Reproject prior-frame froxel scattering with sub-froxel Z-jitter and camera-cut reset; composite into linear HDR **in-place** via `AttachmentLoad::Load` + `ColorBlendMode::PremultipliedAlpha` (`0 B` extra full-res HDR target) on both **Deferred** and **Forward** paths.
4. **C ABI `v1.36` & `Atlantis.Engine` Control:** Expose validated runtime controls (`atlantis_rt_set_volumetric_fog`, `atlantis_rt_clear_volumetric_fog`, `ILightingService.SetVolumetricFog/ClearVolumetricFog`).
5. **Strict Opt-In Zero Overhead:** When `enabled == false` or `density == 0`, allocate `0 B` VRAM, declare `0` RenderGraph passes, and preserve bit-identical output and zero Bistro static regression.

## Non-Goals

- Local volumetric fog volume shapes (boxes/spheres/particles) or 3D procedural density noise textures (deferred to follow-up specs).
- Scene `.scene.txt` / `.ascene` schema serialization or Editor Inspector authoring of Froxel settings (can follow Spec 0346's pattern later if desired).
- Packaging Froxel compute shaders on Android (`android` shader package stays `88` Gfx / `3` CS; Android C++ still builds cleanly with `-Werror` and treats volumetric fog as runtime-unavailable if shaders are absent).
- Replacing existing analytical `camera.fog` (both stay cleanly decoupled so no existing PBR/Deferred/Water/VFX shaders are modified).

## Requirements

### R1 — Shader Contracts & Artifact Budget (`shaders/volumetric_fog/`)

- Add 3 pure Vulkan 1.0 (`OpCapability Shader`) SPIR-V artifacts (tagged `windows_compute runtime` / `windows_deferred runtime`, NOT `android`):
  - `volumetric_fog/inject` (`volumetric_fog_inject.comp.slang`): `[numthreads(8, 8, 1)]`, 8 bindings (`b0` Camera UBO, `b1` CSM shadow sampler, `b2` local shadow sampler, `b3` `VolumetricFogParams` RO SSBO, `b4` `WorldProbeParams` RO SSBO, `b5` `WorldProbeSlot` RO SSBO, `b6` prev scattering RO SSBO, `b7` curr scattering RW SSBO).
  - `volumetric_fog/integrate` (`volumetric_fog_integrate.comp.slang`): `[numthreads(8, 8, 1)]` (1 thread per `(x, y)` column marching `z = 0..63`), 3 bindings (`b0` `VolumetricFogParams` RO SSBO, `b1` curr scattering RO SSBO, `b2` integrated grid RW SSBO).
  - `volumetric_fog/compose` (`volumetric_fog_compose.slang`): fragment-only variant reusing existing fullscreen triangle `VERTEX_ID ambient_occlusion/ao` (`+0` unique VS), `SAMPLER_COUNT 1` (`b0` depth), `FRAGMENT_STORAGE_BUFFER_COUNT 1` (`b10` integrated grid RO SSBO), `FRAGMENT_PUSH_BYTES 64`, `ColorBlendMode::PremultipliedAlpha`.
- Updated manifest budgets: `VS <= 66` (`+0`), `VS + FS <= 274` (`+1` FS), `CS <= 21` (`+2` CS), Android `88` Gfx / `3` CS unchanged.

### R2 — Froxel Grid, Physics & RenderGraph Integration (`src/renderer/`)

- **Adaptive `8`-Aligned Grid & VRAM Cap:**
  - `gridX = clamp(align8(ceil(width / 12)), 32, 128)`, `gridY = clamp(align8(ceil(height / 12)), 16, 72)`, `gridZ = 64`.
  - Packed `uint2` (`8 B/froxel`, pure 32-bit `packHalf2`/`unpackHalf2`) across 3 DeviceLocal SSBOs (`prev`, `curr`, `integrated`) + `256 B` params SSBO -> `13.50 MiB` at `1920x1080` (`<= kVolumetricFogBudget = 16 MiB` hard ceiling), `0.75 MiB` at `320x180`.
  - Exponential Z-slicing: `z(s) = zNear * pow(zFar / zNear, s / 64)` (`zNear = max(cameraNear, 0.1)`, `zFar = maxDistance`).
- **Scattering & Integration Math:**
  - Extinction `sigma_t(P) = density * extinctionScale * exp(-heightFalloff * max(P.y - heightBase, 0.0))`; scattering `sigma_s(P) = sigma_t(P) * albedo`.
  - Normalized Henyey-Greenstein phase `phaseHG(cosTheta, g) = (1 - g^2) / (4*pi * (1 + g^2 - 2*g*cosTheta)^1.5)` for sun, point/spot, and area lights.
  - Analytical Frostbite slice integral per depth step: `sliceT = exp(-sigma_t * dz)`, `sliceS = (L_s - L_s * sliceT) / max(sigma_t, 1e-5)` (smooth limit `L_s * dz` for small `sigma_t`), guaranteeing finite non-negative radiance and `transmittance in [0, 1]`.
  - Temporal reprojection via `prevViewProj` with IGN sub-froxel Z-jitter (`0` when `temporalBlend == 0` for deterministic tests) and automatic history invalidation on camera cut (`> 4 m` translation or `> 30°` rotation), scene generation change, or viewport resize.
- **RenderGraph Placement & In-Place Composition:**
  - Scheduled inside `Renderer::render()` strictly through `RenderGraph`: `volumetric_fog_inject` -> `volumetric_fog_integrate` -> `volumetric_fog_compose` after opaque/SpecularGI/decals/water and before `taa_resolve`/`depth_of_field`/`bloom`/`output_transform`.
  - Uses `AttachmentLoad::Load` + `ColorBlendMode::PremultipliedAlpha` (`output = float4(inscatter, 1.0 - transmittance)` -> `dst * T + inscatter`) in-place on the active HDR target (`0 B` extra HDR VRAM) on both Deferred and Forward paths (`SceneRenderPipeline` ensures sampleable depth when active).
  - Frame-capture isolation: capture views use a deterministic single-frame path (`historyValid = 0`, `temporalBlend = 0` or dedicated capture target without mutating live temporal history).

### R3 — Runtime Host, C ABI `v1.36` & `Atlantis.Engine` (`src/runtime/`, `src/csharp/`)

- **`DynamicLightHost` (`light_host.h` / `light_host.cpp`):** Add `VolumetricFogSettings`, `validateVolumetricFog()`, `setVolumetricFog()`, `clearVolumetricFog()`, `volumetricFog()`, `hasVolumetricFog()` (cleared on `clearAll()`).
- **C ABI `v1.36.0` (`atlantis_runtime_capi.h` / `runtime_capi.cpp`):** Add `AtlantisVolumetricFogV1` (`struct_size`-guarded C11 POD), `atlantis_rt_set_volumetric_fog()`, `atlantis_rt_clear_volumetric_fog()`. Reject invalid `struct_size`, non-finite floats, out-of-range fields, or non-zero `flags` with `ATLANTIS_RESULT_INVALID_ARGUMENT` leaving prior state untouched.
- **`Atlantis.Engine`:** Add `VolumetricFogSettings` (with `.Off`, `.Default`, `.SunShafts` presets), `ILightingService.SetVolumetricFog()` / `ClearVolumetricFog()`, `GameHost` forwarding, P/Invoke marshaling (`NativeTypes.cs`/`NativeMethods.cs`/`NativeBridge.cs`), and `RecordingLightingService` / `NullLightingService`.

### R4 — Zero-Regression, Cross-Platform & Performance Contracts

- `enabled == false` or `density == 0`: `0` GPU passes, `0 B` VRAM, bit-identical output, `0` golden regressions (`image_regression`), zero Bistro static `gpu_span p50` regression.
- Bistro `1920x1080` Deferred High with Volumetric Fog active: GPU overhead `<= 0.75 ms` (`gpu_span` delta on RX 7900 XT), VRAM `<= 16 MiB`.
- `0` Vulkan Validation Layer errors under Debug `ATLANTIS_VVL_FATAL=1` across Deferred, Forward, TAA, Bloom, and capture paths.
- Android `arm64-v8a` Clang `-Wall -Wextra -Werror` builds with `0` warnings / `0` errors (`88/3` Android shaders unchanged); Linux headless CI (GCC 13 + `lavapipe` + Fatal VVL + Tier 3 SDK) passes cleanly.

## Architectural Impact

- **ADR required:** [ADR 0383](../adr/0383-ssbo-froxel-volumetric-fog-gi-coupling-and-inplace-compose.md).
- **Module boundaries:** Preserved (`RHI`, `VulkanBackend`, `RenderGraph`, `AssetSystem`, `World`, `Connection`, `Authoring`, `Remote`, `CLI`, `Editor`, `MCP` untouched).

## Acceptance Criteria

1. **Shader & Unit Tests:** `shader_manifest_tests` (`VS <= 66`, `VS+FS <= 274`, `CS <= 21`, Android `88/3`), `DynamicLightHost` validation tests, C11 header conformance + C ABI `v1.36` validation tests, and `Atlantis.Engine` unit tests pass.
2. **GPU Physical Correctness (`vulkan_backend` & `runtime_capi`, Debug Fatal-VVL = `0` errors):**
   - **Zero-density identity:** `enabled = 0` or `density = 0` produces `0.0` pixel delta vs baseline.
   - **Sun god-rays / shadow occlusion:** Occluded froxels behind a directional shadow caster have measurably lower scattered radiance than sunlit froxels; forward scattering (`g = 0.7`) looking toward the sun exceeds backward scattering (`g = -0.3`).
   - **Spot/Point/Area volumetric beams:** A Spot cone or Area light raises in-cone fog luminance measurably above out-of-cone background while conserving Beer-Lambert transmittance `in [0, 1]`.
   - **WorldProbe GI coupling:** Colored bounced GI from an emissive surface/card tints fog radiance with `giContribution > 0` vs `giContribution == 0`.
   - **Deferred + Forward + Capture isolation:** Works cleanly on both Deferred (`ProbeSurfel`) and Forward (`Off` / `ProbeWorld Low`) paths without corrupting live temporal history during PNG capture.
3. **Regression, Android & Performance:** `image_regression` (`53/53`), `vulkan_backend -L gpu`, `build-android` (`0` warnings / `0` errors), Bistro `1920x1080` Off zero-regression + On GPU timing (`<= 0.75 ms`), and Linux CI 5/5 pass.
