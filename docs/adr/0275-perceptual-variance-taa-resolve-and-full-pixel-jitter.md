# ADR 0275: Exposure-Normalized Perceptual Variance TAA Resolve and Full-Pixel Halton Jitter

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** Accepted in PR #640 (`452ae789`)
- **Related Spec:** [Spec 0234](../specs/0234-perceptual-variance-taa-and-full-pixel-jitter.md)
- **Supersedes (partially):** [ADR 0213](0213-camera-depth-reprojected-temporal-history.md) Decisions 2 & 3 (jitter amplitude and resolve filter/perceptual space; ownership, resource layout, depth reprojection, and blend composition remain unchanged)

## Context

[ADR 0213](0213-camera-depth-reprojected-temporal-history.md) established depth-reprojected ping-pong `RGBA16Float` TAA history with a note anticipating ±0.5 px Halton `(2,3)` phases and linear YCoCg min/max clamping without exposure scaling. In implementation, `kTemporalJitterAmplitude` was reduced to `0.22f` (`±0.11 px`) and `taa_resolve.slang` added an in-loop linear unsharp mask (`+0.075*(center - avg)`) over bilinear history with sky early-out before depth dilation.

P5.30 pass-by-pass measurements against Unity 6.3 HDRP (Bistro `01`–`05`, merged Spec 0230 `9ee5fbd2`) show that this leaves `gradRMS` `+19%..+37%` above Unity with aliased thin silhouettes and haloing, while live `--shader-manifest` ablations upgrading `taa_resolve.slang` alone already improve 5-view MAE by `−0.30..−0.31` RGB8 (5/5 views improve, `0` badHDR, `0` golden regressions). Because Atlantis applies camera exposure in `output_transform` *after* TAA (whereas HDRP pre-exposes *before* TAA), unweighted Reinhard `1/(Y+1)` collapses to `~1.0` on physical exterior radiances (`Y ~ 0.015`) unless normalized by camera `exposureScale`.

## Decision

1. **Full-pixel Halton `(2,3)` jitter (`kTemporalJitterAmplitude = 1.0f`):** Restore the full 8-phase mean-centered Halton `(2,3)` span (`max |x| = 0.430 px`, `max |y| = 0.389 px`, strictly `< 0.5 px`), automatically enclosed by `temporalFrustumClip` with no change to reprojection or AO/SSGI jitter plumbing.
2. **Scene-linear history with exposure-normalized Karis perceptual resolve:** Keep `previousHistory` in unexposed scene-linear HDR (`RGBA16Float`, `log2(distance)` in `.a`) and repurpose `TemporalResolveConstants::padding[0]` as `float exposureScale` (`clamp(exp2(exposureCompensationEv), 1e-4, 1e6)`, preserving `sizeof == 112`). Evaluate Karis compression `w = rcp(max(Y, 0) * exposureScale + 1)` and exact inverse `rcp(max(1 - Y_p * exposureScale, 1e-4))` in YCoCg space, preserving EV invariance without history invalidation on exposure changes.
3. **HDRP-aligned resolve kernel without feedback-loop unsharp masking:** In `taa_resolve.slang`, run 5-tap `+` cross depth dilation *before* the `depth >= 1.0` sky bypass (antialiasing 1-pixel silhouettes against sky while keeping pure sky passthrough), sample history `.rgb` with anti-ringed 5-tap Catmull-Rom bicubic (`c = 0.35`, nearest `.a` depth), clip via 3×3 perceptual variance AABB + temporal-contrast anti-flicker + Playdead `directClipToAabb`, modulate blend (`0.125` base) with `HistoryContrast` and motion, and remove the feedback-loop linear unsharp mask.

## Consequences

### Positive

- Closes sub-pixel edge aliasing and removes feedback-loop ringing across all 5 Bistro views without touching any of the `161` existing image regression goldens.
- Zero RHI, Vulkan Backend, RenderGraph, scene/asset format, SDK, Editor, VRAM (`0 MiB`), or shader manifest count (`150`) changes.
- Produces cleaner, flicker-free temporal history for future multi-bounce temporal SSGI.

### Negative / Trade-offs

- Full-pixel jitter softens 1-pixel un-antialiased edges toward true supersampled edge gradients (reducing `gradRMS` toward Unity HDRP's level rather than artificially boosting it with feedback-loop unsharp masking).
- 5-tap bicubic history adds 4 bilinear texture fetches per opaque pixel over single bilinear sampling (negligible bandwidth at 1080p within `Spec 0170 R6`'s `1.25 ms` budget).

## Alternatives Considered

- **Keep `0.22f` jitter and only upgrade `taa_resolve.slang`:** Rejected — leaves `+10%..+22%` excess `gradRMS` on thin wires/railings because 8 samples only cover 22% of the pixel footprint.
- **Pre-expose HDR color targets before TAA:** Rejected — cascades across Lighting, Bloom, SSGI, DoF, and `output_transform`; algebraic scaling `1/(Y*E+1)` in `taa_resolve.slang` is mathematically identical with zero pipeline churn.
- **PBR/IBL BRDF changes (`DisneyDiffuse` + IBL mip) first:** Deferred to a dedicated P5.31+ Spec because `pbr_surface.slang` affects Forward/Deferred parity and `~100+` committed goldens, and IBL mip remapping must be paired with `.aenv` prefilter v2.
