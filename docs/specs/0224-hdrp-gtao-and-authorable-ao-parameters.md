# Spec 0224 — HDRP-Aligned GTAO Formulation and Authorable Camera AO Parameters

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0224](../plans/0224-hdrp-gtao-and-authorable-ao-parameters.md)
- **Approval:** Approved in PR #620 (`a744587f`)
- **Related ADR(s):** [ADR 0265](../adr/0265-hdrp-gtao-formulation-and-authorable-ao-parameters.md), Accepted

## Summary

Upgrade Atlantis's shared screen-space ambient occlusion (`ambient_occlusion.slang`) from Spec 0214's fixed dual-scale heuristic (`0.55 m + 2.5 m`, linear `0.88` damper) to Unity 6.3 HDRP's `GTAO.compute` horizon-search formulation (`4 slices × 8 uniform linear steps`, `1 - d²/R²` falloff, `0.03` thickness heuristic, no `projLen` grazing bias, `pow(vis, intensity)` post-denoise, `ATLANTIS_SCREEN_AO_STRENGTH = 1.0`) and add an optional, default-omitted camera parameter group `ambient_occlusion_params=<intensity> <radius> <max_radius_px>` (scene source **v25**, artifact **v22**, World `CameraAmbientOcclusion`). Zero new RenderGraph passes, textures, descriptors, or `.spv` files; `161/161` existing goldens remain bit-identical.

## Motivation / Problem Statement

Post-Spec-0220 (`0834168f`, Bistro 5-view MAE `13.9038`) pass-by-pass extraction of Unity `01`–`05` (`ao_at_def`, `uber_in`) vs Atlantis (`ao_visibility`, linear HDR) identifies ambient occlusion as the single largest remaining systematic discrepancy across **all 5 views**:

- Linear HDR `log2(A / U)` shows a `+1.43` to `+1.79 EV` monotonic ramp directly correlated with Unity's AO occlusion (`corr = +0.49..+0.76`, mean `+0.63`).
- Unity Bistro's `Assets/Volumes/Shadows.asset` authors `ScreenSpaceAmbientOcclusion` with `intensity = 1.63`, `radius = 4.0 m`, `m_MaximumRadiusInPixels = 80` (`160 px` at 1080p), `m_StepCount = 16`, `m_DirectionCount = 4`.
- Atlantis currently hardcodes `radius = 0.55/2.5 m`, `maxScreenPx = 220`, `fgJump` damping (`0.55`), `projLen` grazing darkening, half-res `min(depth)` foliage bias, and a linear `ATLANTIS_SCREEN_AO_STRENGTH = 0.88` (`0.12` floor), yielding `AO corr = 0.800` / `AO_MAE = 0.151` vs Unity.
- Full-resolution offline simulation (`960×540` eval + 5×5 bilateral resolve + exact CA/vignette, modulating **indirect diffuse only**) raises AO correlation to `0.894` (`V04: 0.772 → 0.938`, `V05: 0.810 → 0.906`, `AO_MAE: 0.151 → 0.089`) and cuts 5-view MAE from **`13.9038 → 11.8226`** (`−2.081`) at zero EV change (**`11.648`**, `−2.256`, with Interior `+0.15 EV`), while lowering tap count from `80` to `64` taps per half-res pixel.

## Goals

- Persist optional camera AO parameters (`intensity`, `radius`, `maxRadiusPixels`) losslessly with sensible general-purpose defaults (`1.0`, `2.5 m`, `80 px`) so scenes author architectural AO without engine magic constants.
- Align `ambient_occlusion.slang` with HDRP's `GTAO.compute` horizon search, thickness heuristic, resolution-scaled radius cap, and post-denoise `pow(vis, intensity)` output; set `ATLANTIS_SCREEN_AO_STRENGTH = 1.0`.
- Preserve Forward/Deferred AO parity (`cameraDepth`-only), zero new GPU allocations/passes/`.spv` files, and `161/161` existing goldens unchanged.

## Non-Goals

- Full-resolution AO evaluation or temporal AO history buffers (deferred; stays within `kDeferredAoBudget`).
- Binding G-Buffer normals into AO (`depthN` outperformed `gbufN` in offline simulation, `corr 0.852 vs 0.837`, and preserves Forward/Deferred parity).
- Applying screen AO to direct lighting (`directLightingStrength`) or SSGI `hitIrradiance` (offline simulation confirmed AO on `hitIrradiance` double-occludes and worsens 5V MAE `11.82 → 11.95`).

## Requirements

### Functional

- **R1 (Scene grammar & lossless serialization — v25).** Add optional camera node group `ambient_occlusion_params=<intensity> <radius> <max_radius_px>` (omitted by `serializeSceneSource()` when bit-equal to defaults `{1.0f, 2.5f, 80.0f}`, preserving v16–v24 text/artifact bytes):
  - `intensity ∈ (0, 4]` (default `1.0`), `radius ∈ [0.25, 16.0]` metres (default `2.5`), `maxRadiusPixels ∈ [16.0, 256.0]` half-res reference pixels (default `80.0`).
  - Requires `kSceneAmbientOcclusionParamsSourceVersion = 25` when present; composes with v24 lens, v23 `shadow_pcf=1`, and v22 `sky_background: black`.
- **R2 (Artifact schema v22 & World Camera).** Introduce `kSceneAmbientOcclusionParamsArtifactSchemaVersion = 22` with optional camera group bit `32768U` (12-byte per-node trailer: `intensity`, `radius`, `maxRadiusPixels`). Add trailing `CameraAmbientOcclusion` struct to `atlantis::world::Camera`, bump semantic/schema versions (`13 → 14`), and regenerate `world.h`, `World.g.cs`, and `codec_vectors.jsonl` (no C ABI bump).
- **R3 (HDRP GTAO shader & push constants).**
  - Keep `AmbientOcclusionConstants` (`32 B`, embedded in `ScreenSpaceDiffuseGiConstants`) unchanged. Introduce `AmbientOcclusionPassConstants` (`48 B`: `base` + `worldRadius`, `intensity`, `maxRadiusPixels`, `_pad`) on `ambient_occlusion/ao` and `ambient_occlusion/resolve` (`VERTEX_PUSH_BYTES 48`, `FRAGMENT_PUSH_BYTES 48`). Pad `DepthOfFieldConstants` / `depth_of_field.slang` (`32 → 48 B`) since `depth_of_field` shares `VERTEX_ID ambient_occlusion/ao` (all other shared variants are already `≥ 48 B`).
  - In `ao_evaluate`: sample top-left depth per 2×2 quad (avoiding min-depth foliage darkening); compute `fovCorr = extent.y / abs(projection.y) * 0.25`, `radInPx = max(16.0, maxRadiusPixels * sqrt(extent.x * extent.y / (960.0 * 540.0)))`, `radSS = clamp(worldRadius * fovCorr / z, 8.0, radInPx)`, `rayStep = max(1.0, radSS / 9.0)`. Evaluate `4` IGN-rotated slices × `8` uniform linear steps/side from `maxH = -1.0` with `UpdateHorizon` (`cand > maxH ? lerp(maxH, cand, saturate(1 - d²/R²)) : lerp(maxH, cand, 0.03)`), integrating cosine-weighted horizon arcs without `projLen` bias.
  - In `ao_resolve`: apply `pow(saturate(resolved), intensity)` after the 5×5 cross-bilateral filter. Set `ATLANTIS_SCREEN_AO_STRENGTH = 1.0` across AO-enabled Forward, Deferred resolve, and Deferred SSGI shaders.
- **R4 (Invariance & studio safety).** When `ambientOcclusion == Off`, zero AO passes execute and all `161/161` goldens stay bit-identical. With default parameters on studio scenes (`[spec0214]`), open flat floors remain neutral (`≥ 248`), sky stays `255`, crevices occlude (`≤ 175`), and multi-bounce albedo monotonicity holds.

### Non-functional

- **Performance:** `64` depth taps/half-res pixel (down from Spec 0214's `80` taps); zero new passes or bandwidth allocations.
- **Memory & Manifest:** Zero new textures/buffers/descriptors (`kDeferredAoBudget` unchanged); `shader_manifest.json` unchanged (`149` entries).
- **Portability:** Core Vulkan 1.0 / SPIR-V 1.0; identical path on Windows and Android.

## Architectural Impact

- **Data format & World schema:** Bumps scene source to **v25**, artifact to **v22**, and semantic version `13 → 14`; adds trailing `CameraAmbientOcclusion` to `world::Camera` and regenerated gameplay C++/C# bindings.
- **ADR:** Recorded in [ADR 0265](../adr/0265-hdrp-gtao-formulation-and-authorable-ao-parameters.md) (superseding ADR 0255 D1 in part; D2–D4 unchanged).
- **Unchanged:** RHI, RenderGraph, Renderer/World module boundaries, C ABI version, `ssgi_trace` / `ssgi_compose`, and dependencies.

## Alternatives Considered

- **Hardcode `intensity=1.63, radius=4.0` in shader (no schema change):** Rejected — embeds Bistro-specific tuning into engine defaults and over-occludes small studio scenes.
- **Upgrade shader at fixed `intensity=1.0` only:** Captures `−1.50 RGB8` (`13.90 → 12.41`) but leaves `≈0.6–0.8 RGB8` on the table and prevents matching authored HDRP `Shadows.asset` volumes.
- **Bind G-Buffer normals into AO:** Rejected — adds descriptor divergence between Forward/Deferred and scored slightly worse than depth normals (`corr 0.837 vs 0.852`).

## Testing & Verification Plan

- **Unit tests (R1, R2):** v25 parse/serialize round-trip, default omission, domain refusals, v22 cook/decode conformance, World schema/property access, generated bindings & codec vectors.
- **GPU tests (R3, R4):** Existing `[spec0214]` neutrality/crevice/multi-bounce test passes; new `[spec0224]` GPU test verifies `intensity` monotonicity (`intensity=2.0` strictly darker than `0.5` in crevices, equal `255` on sky) and `radius` reach under Fatal VVL.
- **Regression:** Full non-GPU/GPU CTest suites and `161/161` image-regression goldens unchanged (**zero golden refresh**).
- **Bistro 5-view live verification (content):** Author `ambient_occlusion_params=1.63 4 80` on Bistro cameras (test both `dEV=0` and optional interior `+0.15 EV`, disclosed as content). Target 5-view MAE `≤ 12.1` (offline sim predicts `11.82` at `dEV=0` / `11.65` with int `+0.15 EV`, plus live specular IBL AO gain); no view regresses `> 0.3` vs P5.26; `0` bad HDR.
- **Gates:** `--gate --applies` + formal perf gate (report `incomparable` honestly if host driver has no baseline); Android build status note.
