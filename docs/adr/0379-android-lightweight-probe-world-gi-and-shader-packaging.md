# ADR 0379: Forward-Path Mobile `ProbeWorld` GI (`mobileLocal64`) & Android Compute Shader Packaging

- **Status:** Accepted
- **Date:** 2026-12-27
- **Spec:** [Spec 0345](../specs/0345-android-lightweight-probe-world-gi.md)
- **Plan:** [Plan 0345](../plans/0345-android-lightweight-probe-world-gi.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

Desktop real-time GI ([Spec 0338](../specs/0338-gi-quality-tiers.md)) runs exclusively inside `RenderPath::Deferred` (`ATLANTIS_DEFERRED_FRAME`), leaving Android (`arm64-v8a`, Forward-only TBDR) and `RenderPath::Forward` without real-time indirect lighting. Bringing full Deferred G-buffers (`3×` RGBA16F/RGBA8 MRTs + sampleable depth + fullscreen resolve) to mobile would consume `~50 MiB` of VRAM and trigger tile-memory spills on Adreno/Mali GPUs.

Meanwhile, Atlantis already compiles pure-Vulkan-1.0 `ProbeWorld` compute passes (`roma_rotate`, `light_surfaces`, `world_probe_update_scene`) that read no G-buffer at all, and Forward PBR fragment variants (`deferred/probe_gi/*`, `ATLANTIS_TRANSPARENT_GI=1`, `2` read-only fragment SSBOs `b10..b11`) that evaluate `ProbeWorld` diffuse GI, rough reflection sky-leak suppression, and fog GI directly in the Forward pass.

## Decisions

### D1 — Run `GiQualityTier::Low` (`ProbeWorld` Near-Only) Directly on the Forward Pass

- Admit `GiQualityTier::Low` (and explicit `DiffuseGiMode::ProbeWorld` with `SpecularGiMode::Off`) on `RenderPath::Forward` across Android, Windows, and Linux; keep `Medium` / `High` (`ProbeSurfel` + Hybrid `SpecularGi`) strictly Deferred-only.
- Execute the existing RenderGraph Near-only `ProbeWorld` compute passes (`nearUpload`, `romaRotate`, `lightSurfaces`, `worldProbeUpdate`) ahead of the Forward Main Pass and bind `deferred/probe_gi/*` (`ATLANTIS_TRANSPARENT_GI=1`, `depthWriteEnabled = true` for opaque/mask, `false` for blend) on `PbrDirectLit` draw items, with graceful fallback to standard Forward shaders for skinned, instanced, or non-`PbrDirectLit` meshes.
- Keeps **0 G-buffer MRTs**, **+0 new repo shaders**, and **zero C ABI version bump** (`v1.33`), while allowing Windows GPU / Debug Fatal-VVL and Linux CI to execute and verify the exact mobile Forward GI code path.

### D2 — Mobile Near-Only `WorldProbeGridConfig::mobileLocal64()` Preset (`~2.82 MiB` VRAM)

- Introduce `WorldProbeGridConfig::mobileLocal64()`: `12 × 6 × 12` probes (`864` total, `1.0 m` spacing, `12 × 6 × 12 m` Near box), `64³` ROMA-2Z, `65,536` max surface records, `staggeredStride = 6` (`144` probes/frame), `FarCascade = Off`.
- Selected automatically on `__ANDROID__` and `RenderPath::Forward` (`~2.82 MiB` GPU VRAM vs `10.31 MiB` Desktop Deferred `Low`), while Desktop Deferred `Low..High` retains `bistroLocal128`/`96` + `bistroFar64` unchanged.

### D3 — Minimal Android Manifest Packaging & Runtime Soft-Fallback

- Extend the `"android"` shader manifest group with the `3` existing `ProbeWorld` compute SPIR-Vs and `20` existing `deferred/probe_gi/*` fragment-only variants (`+0` vertex SPIR-Vs, `0` G-buffer/resolve/motion shaders), and extend `android/app/build.gradle` + `extractShaderManifest()` to package/extract `"android"` compute entries.
- Allow `populateShaderArtifactTable()` to load `deferred/probe_gi/*` on Forward/Android without lifting the exclusion on Deferred G-buffer/resolve/motion shaders.
- Preserve automatic runtime capability soft-fallback (`!caps.supported` or `maxPerStageDescriptorStorageBuffers < 9` or missing shader -> legacy Forward SH IBL) and keep `android_main.cpp` default GI tier `Off` (opt-in via C ABI / `GameHostOptions.GiQualityTier = Low`).

## Consequences

- **Positive:** Real-time multi-bounce diffuse GI + rough sky-leak suppression + height-fog GI + Wave 15A incremental dynamic occlusion/emissive + Wave 15B indirect area-light GI on Android `arm64-v8a` and Forward Desktop at `~2.82 MiB` VRAM, `+0` new repo shaders, and full Fatal-VVL / CI testability.
- **Trade-offs:** Android APK grows by `3` compute + `20` fragment-only SPIR-Vs (`~200–300 KiB` compressed); skinned/instanced meshes on Forward `Low` fall back to standard Forward SH IBL until a future skinned/instanced probe-GI variant spec is warranted; `Forward` + `Low` C ABI/CLI tests from Spec 0338 are updated to expect `Low` admission and `Medium`/`High` refusal.

## Alternatives Considered

1. **Enable full `ATLANTIS_DEFERRED_FRAME` on Android:** Rejected due to `~50 MiB` G-buffer MRT VRAM, mobile TBDR tile-memory spill, and `40+` additional Deferred G-buffer/resolve/passthrough shaders in the APK.
2. **CPU-only SH light-probe baking on Android:** Rejected because it forks GI semantics from desktop ROMA-2Z `ProbeWorld` and loses dynamic lighting, dynamic occlusion, and emissive GI parity.
3. **Require a new C ABI `v1.33` flag for mobile GI:** Rejected because `AtlantisRenderOptions::gi_quality_tier` and `atlantis_rt_set_gi_quality_tier` (`v1.28+`) already model `Off / Low / Medium / High` cleanly.
