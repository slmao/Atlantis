# Spec 0343: Filmic Tone Mapping (ACES / AgX), Color Grading Stack & Aerial-Perspective Sun-Scattering Fog

- **Status:** Approved (slmao, 2026-12-27) | **Author:** slmao | **Created:** 2026-12-27
- **Plan:** [Plan 0343](../plans/0343-filmic-tonemap-color-grading-and-aerial-fog.md) | **ADR:** [ADR 0377](../adr/0377-filmic-output-transform-and-zero-ubo-sun-inscattering-fog.md) (`Accepted`)

## Summary

Upgrades Atlantis's presentation pipeline from fixed Reinhard (`x / (1 + x)`) and flat-color height fog to opt-in filmic tone mapping (**ACES Fitted** and **AgX**), an analytical **Color Grading Stack** (exposure bias, white balance temperature/tint, linear contrast, saturation, and 3-way Lift/Gamma/Gain), and **Aerial-Perspective Sun-Scattering Fog** (dual-lobe Mie forward scattering toward the primary directional light), exposed via an additive **C ABI `v1.33`** and `Atlantis.Engine.ILightView`. Delivers zero extra render passes, `0 B` extra VRAM, `0 B` `CameraUniform` growth, and bit-identical output when disabled.

## Goals / Non-Goals

- **Goals:** Eliminate Reinhard midtone desaturation/flatness and uniform grey horizon haze across Deferred and Forward paths; compose cleanly with existing `ShadowGrade`, `LookLut`, and `Lens` effects inside the single `output_transform` pass (`112 B <= 128 B` push constants, `+1` fragment SPIR-V, `+0` VS, `+0` CS, Android supported); `0 B` steady-state CPU/managed allocation; `169/169` goldens and C ABI `v1.15`–`v1.32` untouched.
- **Non-Goals:** Replacing `Reinhard` as the default for existing scenes; volumetric raymarched froxel fog or shadowed god-rays; scene-file schema / authoring-format edits or Editor UI panels (deferred to a follow-up Studio spec); auto-exposure / histogram adaptation.

## Requirements

- **R1 — Filmic Tone Mapping & Analytical Color Grading (`shaders/common/filmic_tonemap.slang`, `shaders/output_transform/output_transform.slang`):**
  - Keep existing `output_transform_unorm`, `output_transform_srgb`, `output_transform_shadow_grade`, and `output_transform_look_lut` SPIR-Vs unchanged.
  - Add one fragment-only variant `output_transform_filmic` (`DEFINES ATLANTIS_FILMIC_GRADE=1`, sharing `output_transform_unorm` vertex SPIR-V, `SAMPLER_COUNT 2`, `FRAGMENT_PUSH_BYTES 112`, `GROUPS core runtime android`) controlled by specialization constants `kEncodeSrgb` (`id=0`), `kApplyShadowGrade` (`id=1`), `kApplyLens` (`id=2`), `kToneMapOperator` (`id=3`: `0=Reinhard`, `1=AcesFitted`, `2=AgX`), and `kApplyLookLut` (`id=4`).
  - Evaluation order in `output_transform_filmic`:
    1. Existing `kApplyLens` (CA + vignette) in linear HDR.
    2. Exposure (`exposureMultiplier`) -> linear LMS white balance (`temperature ∈ [-1, 1]`, `tint ∈ [-1, 1]`) -> linear log-pivot contrast around `0.18` (`contrast ∈ [0.25, 2.5]`).
    3. Tone map: `Reinhard` (`c / (1 + c)`), `AcesFitted` (Stephen Hill Rec.709 RRT+ODT fit), or `AgX` (Rec.709 inset -> `log2` 6th-order sigmoid -> outset, with optional `agxPunchy ∈ [0, 1]` punchy look blend).
    4. Display-linear `[0, 1]` Rec.709 saturation (`saturation ∈ [0, 2]`) -> 3-way Lift/Gamma/Gain (`pow(saturate(c * gain + lift * (1 - c)), invGamma)`).
    5. Existing optional `applyShadowGrade`, `applyLookLut`, and `kEncodeSrgb`.
  - When `kApplyLookLut == false`, binding `1` binds the already-readable HDR input texture (zero dummy texture allocation, zero VVL unbound-descriptor warnings).
- **R2 — Aerial-Perspective Sun-Scattering Fog (`shaders/common/aerial_fog.slang`):**
  - Repurpose existing explicit `FogData::_pad` (offset `28`, `sizeof(FogData) == 32`, `CameraUniform` `14,704 B` unchanged) as `float sunInscatter = 0.0f` (`[0, 4]`).
  - Add pure Vulkan 1.0 helper `applyFogSunInscattering(baseFogColor, worldPos, camPos, dirLightCount, dirLightDir, dirLightColor, sunInscatter)`: exact no-op when `sunInscatter <= 0` or `dirLightCount == 0`; otherwise adds dual-lobe Mie forward-scattering radiance `dirLightColor * (0.25 * cosTheta^2 + 0.75 * cosTheta^8) * sunInscatter` where `cosTheta = max(dot(normalize(worldPos - camPos), normalize(-dirLightDir)), 0)`.
  - Apply consistently across Deferred Resolve (`resolve.slang`), Water (`water_surface.slang`), GPU Foliage Scatter (`foliage_scatter.slang`), VFX (`vfx_lighting.slang`), and Forward PBR/terrain shaders (`pbr_*`).
- **R3 — Renderer Integration (`src/renderer/`):**
  - Add `ToneMapOperator`, `ViewColorGradingSettings` (`isDefault()` fast-path check), and `FilmicOutput` in `renderer.h` / `scene_render_pipeline.h`.
  - `SceneRenderPipeline::prepareFilmicOutput(...)` lazily caches `output_transform_filmic` pipelines by `(format, toneMapOperator, shadowGradeActive, lookLutActive, lensActive)` only when `!effects.colorGrading.isDefault()`; default settings stay on the untouched legacy output-transform path.
  - `Renderer::drawFrame()` binds `params.filmicOutput` inside the existing `output_transform` pass (`0` new passes, `0 B` extra RT) and clamps `cameraEv + exposureBiasEv` to `[kExposureCompensationEvMin, kExposureCompensationEvMax]`.
- **R4 — Runtime `DynamicLightHost`, C ABI `v1.33` & C# SDK:**
  - Extend `DynamicLightHost` (`light_host.*`) with validated `ColorGradingSettings` (`setColorGrading`, `clearColorGrading`, `colorGrading`, `hasColorGrading`) and propagate `fogSunInscatter` into `FogData::sunInscatter` inside `applyAtmosphereOverride()` regardless of `overrideFog`.
  - Forward `lightHost_.colorGrading()` in `RuntimeApplication` and `frame_capture.cpp` (parity across live, headless, and `captureLook`).
  - Bump `ATLANTIS_CAPI_VERSION_MINOR = 33u`; add `AtlantisToneMapOperator`, `AtlantisColorGradingV1` (`80 B`, `struct_size` validated), `atlantis_rt_set_color_grading`, and `atlantis_rt_clear_color_grading` (`v1.15`–`v1.32` untouched).
  - Add C# `ToneMapOperator`, `ColorGradingSettings` (`Default`, `FilmicAces`, `FilmicAgx`), and `ILightView.SetColorGrading` / `ClearColorGrading` (`EmptyLightView`, `HeadlessLightView`, native `_abiMinor >= 33u`, `0 B` steady-state alloc).

## Architectural Impact

Zero RHI, Vulkan Backend, RenderGraph, or `CameraUniform` layout-size changes. Adds 1 fragment SPIR-V (`uniqueVS <= 66`, `totalGfx <= 273`, `uniqueCS <= 19`, Android `67 -> 68`), extends `SceneRenderPipeline` / `Renderer` / `DynamicLightHost`, and adds additive C ABI `v1.33` + `ILightView` methods. Rationale in [ADR 0377](../adr/0377-filmic-output-transform-and-zero-ubo-sun-inscattering-fog.md).

## Verification & Risks

- **Tests:** `spirv-val --target-env vulkan1.0` + `shader_manifest_tests` (`<= 66` VS, `<= 273` total graphics, `<= 19` CS, `68` Android); `DynamicLightHost` color-grading validation & `FogData::sunInscatter` unit tests; Fatal-VVL GPU test (`filmic_tonemap_gpu_tests.cpp`) verifying ACES/AgX highlight rolloff vs Reinhard, temperature/contrast/saturation/lift-gamma-gain, fog sun-inscattering directional lobe (sunward > anti-sunward), composition with `ShadowGrade`/`LookLut`/`Lens`, and clean clear; C11 `v1.33` + `project_model` `1.33.` + C# `HeadlessLightView` (`0 B` alloc); all `169/169` goldens bit-identical; live Tidefront V0.10d Fatal-VVL (`0` errors) + RenderDoc + concept-art visual review.
- **Risks:** Over-saturated or overly dark shadows if callers stack aggressive `contrast` + `agxPunchy` + `LookLut` simultaneously (mitigated: clamped finite validation ranges, clear defaults matching Reinhard/identity, and per-atmosphere visual calibration in Tidefront).
