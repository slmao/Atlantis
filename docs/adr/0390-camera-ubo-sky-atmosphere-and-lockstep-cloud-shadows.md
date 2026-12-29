# ADR 0390: CameraUniform Procedural Sky & Lockstep Analytical Cloud Shadows (C ABI v1.40)

- **Status:** Accepted (slmao, 2026-12-30) | **Date:** 2026-12-30 | **Author:** slmao | **Spec:** [Spec 0356](../specs/0356-procedural-sky-and-cloud-shadows.md)

## Context

Atlantis currently renders sky backgrounds and water/IBL sky fallbacks solely from static pre-baked `.aenv` cubemaps (`sky.slang`, `resolve.slang`, `water_surface.slang`), and casts directional shadows exclusively from finite-range CSM geometry (`directional_shadow.slang`). When a game switches sun elevation or weather presets at runtime (e.g., Golden Dusk -> Storm Squall -> Clear Noon), a single static `.hdr` skybox mismatches the sun azimuth, water reflects sunny skies during a storm, diffuse SH ambient stays locked to the baked sky, and open terrain/water lacks dynamic drifting cloud shadow variation. Meanwhile, `sky_background_gpu_tests.cpp` binds a legacy `464 B` UBO to `sky.slang` (reading only the leading `128 B`), and `ADR-0159` caps per-set samplers at `8`.

## Decision

1. **Pack `SkyAtmosphereData` (`112 B`) in `CameraUniform` Tail (`14,704 -> 14,816 B`):** Store both physical sky parameters (`80 B`) and drifting cloud shadow parameters (`32 B`) in the existing camera UBO immediately after `VegetationWindData` and before `planarScreenToUv` (`14,832 <= 16,384 B` Vulkan 1.0 guaranteed minimum UBO floor). This requires **zero** new descriptor bindings (`ADR-0159` untouched), **zero** extra RenderGraph passes, **zero** extra VRAM, and reaches every shading pass (Deferred, Forward, Android, Terrain, Water, ProbeGI, Froxel Volumetric Fog) automatically.
2. **Lockstep Analytical Cloud Layer Across Sky & Directional Shadows:** Evaluate one shared 4-octave FBM cumulus coverage function (`shaders/common/procedural_sky.slang`) on a virtual cloud plane `y = cloudAltitudeMeters` both when tracing sky/water rays upward and when projecting world points along `toSun` inside `directional_shadow.slang`. Cloud shapes seen in the sky and water reflections match the drifting shadows moving across terrain, foliage, GI probes, and volumetric sun shafts 1-to-1 with zero shadow-map texture allocation.
3. **Preserve Legacy `sky.slang` & Add Fragment-Only `sky/procedural_sky` (`+0` VS, `+1` FS):** Keep legacy `sky.slang` (`128 B` UBO) untouched so existing Forward sky tests and goldens remain bit-identical. Register one fragment-only variant `sky/procedural_sky` (reusing `sky` VS, `SAMPLER_COUNT 0`, `GROUPS windows_deferred runtime android`) for Forward procedural sky, while Deferred (`resolve.slang`) and Water (`water_surface.slang`) evaluate `procedural_sky.slang` inline when `skyParams0.x > 0.5`.
4. **Cached CPU L2 Sky SH Irradiance & Additive C ABI `v1.40`:** When `driveAmbientSh` is enabled, integrate the matching analytical sky over 256 Fibonacci directions on CPU (cached on parameter/sun hash -> `0` steady-state work) into `camera.irradianceSh[0..8]` so diffuse ambient and fog sky-tint track dynamic weather cleanly. Expose `AtlantisSkyAtmosphereV1` (`112 B`) via `atlantis_rt_{set,clear}_sky_atmosphere` (`v1.40`) on `DynamicLightHost` and `ILightView` (`_abiMinor >= 40u`).

## Consequences

- **Positive:** Unified physical sky, dynamic weather water reflections, drifting battlefield cloud shadows (including GI and volumetric god-rays), and synced diffuse sky ambient across Windows, Linux `lavapipe`, and Android with `+0` passes, `0 B` VRAM, `+0` VS, `+1` FS, and bit-identical `169/169` goldens when off.
- **Negative / Trade-offs:** Uses `112 B` of the remaining `1,664 B` `CameraUniform` headroom (`1,552 B` remains under `16 KB`); does not re-prefilter specular IBL cubemap mips for arbitrary glossy opaque meshes (water and sky reflect live procedural sky directly; dynamic cubemap IBL baking remains a clean future extension if needed).

## Alternatives Considered

- **Multi-pass Bruneton/Hillaire sky LUTs (Transmittance + Multi-Scattering + SkyView):** Rejected for P0-3 — adds 3–4 RenderGraph passes, LUT VRAM targets, and sampler bindings (`ADR-0159`) while still needing a separate cloud shadow mechanism; analytical Rayleigh/Mie + lockstep FBM covers RTS/3D dynamic weather immediately with `0 B` VRAM and can upgrade to LUTs later behind the same C ABI.
- **Projected 2D Cloud Shadow Texture bound to every shader:** Rejected — breaks the `8`-sampler descriptor cap in `resolve.slang` / `pbr_ibl_normal_map.slang` and requires managing/uploading noise textures across Forward, Deferred, GI, and Volumetric Fog.
- **Widening legacy `sky.slang` UBO directly:** Rejected — breaks `sky_background_gpu_tests.cpp`'s `464 B` camera UBO fixture under VVL.
