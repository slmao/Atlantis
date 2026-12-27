# ADR 0377: Single-Variant Filmic Output Transform & Zero-UBO-Growth Sun-Inscattering Fog

- **Status:** Accepted | **Date:** 2026-12-27 | **Deciders:** slmao | **Spec:** [Spec 0343](../specs/0343-filmic-tonemap-color-grading-and-aerial-fog.md)

## Context

`output_transform.slang` currently hardcodes naive Reinhard tone mapping (`c / (1 + c)`), which flattens bright sunlight and desaturates midtones, while height fog blends toward a single uniform `camera.fog.color` with no directional solar forward-scattering. Existing direct renderer tests and `169/169` golden regressions depend on the exact `32 B / 44 B / 48 B` push-constant layouts of the four current `output_transform_*` shaders and on `CameraUniform`'s `14,704 B` std140 layout.

## Decision

1. **One additive fragment variant (`output_transform_filmic`, `112 B` push constants) + specialization constants over expanding existing variants or adding a separate grading pass:** Keep existing `output_transform_{unorm,srgb,shadow_grade,look_lut}` SPIR-Vs untouched for zero-regression compatibility and add a single `ATLANTIS_FILMIC_GRADE` fragment shader sharing `output_transform_unorm`'s vertex SPIR-V (`+1` FS, `+0` VS, `+0` CS, `+0 B` VRAM, `0` extra passes). Specialization constants (`kEncodeSrgb`, `kApplyShadowGrade`, `kApplyLens`, `kToneMapOperator`, `kApplyLookLut`) compile out unused branches cleanly while fitting all grading, shadow-grade, LUT, and lens parameters in `112 B <= 128 B` (Vulkan 1.0 guaranteed minimum). When `kApplyLookLut == false`, binding `1` binds the already-readable HDR input target to satisfy descriptor completeness without allocating dummy textures.
2. **Repurpose `FogData::_pad` (offset `28`) as `FogData::sunInscatter` over extending `CameraUniform`:** `FogData` already carries an explicit 4-byte trailing pad (`0.0f` everywhere) inside the fixed `32 B` block at offset `2512`. Reusing it as `sunInscatter` delivers dual-lobe Mie sun-scattering across Deferred Resolve, Water, Foliage, VFX, and Forward PBR shaders with `0 B` UBO growth, `0` offset churn, and bit-identical behavior when `0.0f`.
3. **Host `ColorGradingSettings` on `DynamicLightHost` + additive C ABI `v1.33` (`AtlantisColorGradingV1`):** Co-locating runtime tone-mapping, color-grading, and `fog_sun_inscatter` controls beside `AtmosphereOverride` and `ContactShadowSettings` on `DynamicLightHost` and `ILightView` keeps `AtlantisAtmosphereOverride` (`64 B`) ABI-frozen, guarantees `0 B` steady-state CPU/managed allocation, and works identically in live, headless, and `captureLook` frames.

## Consequences

- **Pros:** Zero RHI/Vulkan/RenderGraph/UBO-size changes; zero extra VRAM or render passes; Android supported natively (`+1` tiny fragment shader); 100% bit-identical legacy default path.
- **Trade-offs:** Analytical grading parameters are runtime-configured via C ABI / C# SDK rather than serialized in `.ascene` camera files in this spec (scene-file authoring and Editor Studio grading panels remain clean additive follow-ups).

## Alternatives Considered

- **Widening push constants on existing `output_transform_unorm/srgb`:** Rejected — breaks push-constant size validation in existing direct tests/callers pushing `32 B`.
- **Separate post-tonemap color-grading fullscreen pass:** Rejected — wastes a full-resolution RT read/write, extra RenderGraph pass, and memory bandwidth when `output_transform` already touches every pixel once.
- **Appending a new block to `CameraUniform` for fog scattering:** Rejected — shifts or grows the `14,704 B` camera UBO across dozens of shaders unnecessarily when `FogData::_pad` is already reserved and zero-initialized.
