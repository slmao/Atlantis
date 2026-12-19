# ADR 0265: HDRP-Aligned GTAO Formulation and Authorable Camera AO Parameters

- **Status:** Accepted
- **Date:** 2026-12-19
- **Deciders:** slmao
- **Acceptance:** Accepted in PR #620 (`a744587f`)
- **Related Spec:** [Spec 0224](../specs/0224-hdrp-gtao-and-authorable-ao-parameters.md)
- **Supersedes (in part):** [ADR 0255](0255-multiscale-gtao-multibounce-and-2d-physical-ssgi.md) Decision 1 (Decisions 2–4 unchanged)

## Context

Post-Spec-0220 five-view pass attribution against Unity 6.3 HDRP Bistro (`01`–`05`) revealed a consistent `+1.43` to `+1.79 EV` brightness ramp correlated with Unity's AO occlusion (`corr = +0.49..+0.76`). Comparing `ambient_occlusion.slang` against Unity's `GTAO.compute` and Bistro's `Shadows.asset` (`intensity=1.63, radius=4.0 m, maxRadiusInPixels=80`) exposed five discrepancies: hardcoded small radius (`0.55/2.5 m`) and linear `0.88` strength floor (`0.12`), oversized `220 px` screen cap, `fgJump` damping that starves architectural occlusion, `projLen` grazing-wall darkening, and half-res `min(depth)` foliage bias. Full-resolution offline simulation of HDRP's GTAO kernel reduces 5-view AO MAE by `26%–59%` (`V04 corr 0.772 → 0.938`) and drops 5-view RGB8 MAE from `13.90 → 11.82` at zero EV change (`−2.08 RGB8`) with fewer depth taps (`64` vs `80`).

## Decision

1. **Upgrade `ambient_occlusion.slang` to HDRP's `GTAO.compute` formulation** (4 IGN-rotated slices × 8 uniform linear steps/side, top-left depth representative, resolution-scaled screen radius cap with `0.25` FOV scale, `UpdateHorizon` `1 - d²/R²` falloff + `0.03` thickness heuristic, cosine-weighted arc integral without `projLen` bias, and post-resolve `pow(saturate(vis), intensity)`), keeping `cameraDepth`-only inputs shared by Forward and Deferred.
2. **Replace the hardcoded `ATLANTIS_SCREEN_AO_STRENGTH = 0.88` floor with `1.0`** so `intensity` is the single physical occlusion control; keep Jimenez multi-bounce diffuse AO, Lagarde specular AO, and `ssgi_compose.slang` (ADR 0255 D2–D4) unchanged.
3. **Add optional, default-omitted `ambient_occlusion_params=<intensity> <radius> <max_radius_px>`** (defaults `{1.0, 2.5, 80.0}`, scene source **v25**, artifact **v22**, trailing `world::CameraAmbientOcclusion`) rather than hardcoding Bistro parameters into the engine.
4. **Pass AO parameters via a dedicated `48 B` `AmbientOcclusionPassConstants`** while keeping `AmbientOcclusionConstants` (`32 B`) unchanged for `ScreenSpaceDiffuseGiConstants`, and pad `DepthOfFieldConstants` (`32 → 48 B`) to match the shared `ambient_occlusion/ao` vertex shader with zero new `.spv` files.

## Consequences

### Positive

- Closes `≈2.1–2.3 RGB8` of the remaining 5-view Bistro gap across all 5 views simultaneously while cutting AO depth taps (`80 → 64`).
- Eliminates hardcoded scene-specific AO tuning; studio scenes retain conservative defaults (`1.0 / 2.5 m / 80 px`) while architectural scenes author HDRP-equivalent settings cleanly.
- Zero new RenderGraph passes, GPU allocations, descriptor bindings, or `.spv` entries; `161/161` existing goldens remain bit-identical.

### Negative / Trade-offs

- Bumps scene source to v25, artifact to v22, and semantic version `13 → 14` with regenerated C++/C# bindings (additive, zero C ABI bump).
- `DepthOfFieldConstants` gains 16 bytes of unused padding (`32 → 48 B`) to keep sharing `ambient_occlusion.vert.spv` without adding a shader artifact.

## Alternatives Considered

- **Hardcode `intensity=1.63, radius=4.0` globally:** Rejected — violates engine generality and over-darkens small studio scenes.
- **Shader-only upgrade at fixed `intensity=1.0`:** Leaves `≈0.6–0.8 RGB8` unresolved and prevents matching authored HDRP `Shadows.asset` settings.
- **Bind G-Buffer normals into AO:** Rejected — breaks Forward/Deferred shader parity and scored slightly lower than depth normals (`corr 0.837 vs 0.852`).
