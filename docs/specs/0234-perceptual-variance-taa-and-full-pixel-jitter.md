# Spec 0234 — Exposure-Normalized Perceptual Variance TAA and Full-Pixel Halton Jitter

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0234](../plans/0234-perceptual-variance-taa-and-full-pixel-jitter.md)
- **Approval:** Approved in PR #640 (`452ae789`)
- **Related ADR(s):** [ADR 0275](../adr/0275-perceptual-variance-taa-resolve-and-full-pixel-jitter.md) (Accepted)

## Summary

Upgrade Atlantis's camera Temporal Antialiasing (`taa_resolve.slang`, `TemporalResolveConstants`, and `kTemporalJitterAmplitude`) to exposure-normalized Karis/Reinhard perceptual-space variance clipping, Playdead AABB ray clipping, 5-tap Catmull-Rom bicubic history sampling with anti-ringing, sky-silhouette depth dilation, `HistoryContrast` blend damping, and full-pixel 8-phase Halton `(2,3)` jitter (`kTemporalJitterAmplitude = 1.0f`, staying strictly within `±0.43 px < ±0.50 px`). Zero scene/asset format, RHI, Vulkan Backend, RenderGraph, VRAM, or golden-baseline (`161/161`) changes.

## Motivation / Problem Statement

Post-Spec-0230 (`9ee5fbd2`, Bistro P5.29: 5-view MAE `9.7305`, `ExtAvg = 11.2226`, `IntAvg = 7.4924`), layered pass-by-pass attribution against Unity 6.3 HDRP identifies TAA edge aliasing and feedback-loop unsharp ringing as the highest-leverage zero-golden-churn engine gap:

- **Under-jittered geometric coverage:** `kTemporalJitterAmplitude = 0.22f` (`±0.11 px`) samples only 22% of the pixel footprint, leaving thin wires, railings, foliage, and cutlery aliased (`gradRMS` is `+19%..+37%` above Unity across all 5 views: `16.55 vs 12.10` on `V01`, `17.69 vs 13.55` on `V02`).
- **Linear clamping & feedback-loop ringing:** `taa_resolve.slang` clamps bilinear history to a raw 3×3 linear YCoCg min/max box without Karis perceptual tone-weighting (and without accounting for Atlantis applying camera exposure *after* TAA in `output_transform`), then injects a linear unsharp mask (`+0.075*(center - avg)`) back into the temporal history buffer.
- **Sky-silhouette history reset:** Early-returning on `centerDepth >= 1.0` *before* depth cross-dilation wipes history on 1-pixel geometry silhouettes against the sky whenever jitter lands on a sky sample.
- **Live `--shader-manifest` evidence (even before raising jitter to `1.0f`):** Upgrading `taa_resolve.slang` alone cuts 5-view MAE `9.7305 → 9.4196–9.4348` (`−0.30` to `−0.31` RGB8, **5/5 views improve**, `0` badHDR), with full-pixel Halton jitter (`1.0f`) closing the remaining edge `gradRMS` gap toward `~9.0–9.2`.

## Goals

- Replace linear min/max + bilinear + in-loop unsharp TAA resolve with exposure-normalized Karis perceptual-space 3×3 variance AABB + Playdead `DirectClipToAABB` + anti-ringed 5-tap Catmull-Rom bicubic history + `HistoryContrast` blend modulation.
- Perform cross depth dilation before sky bypass so 1-pixel silhouettes against the sky antialias cleanly while pure open sky retains exact passthrough (`skyMaxDiff <= 1`).
- Pass camera exposure scale (`clamp(exp2(exposureCompensationEv), 1e-4, 1e6)`) in `TemporalResolveConstants`'s existing unused padding slot (`sizeof == 112` unchanged) so Karis tone-weighting is invariant to physical scene EV.
- Restore full-pixel 8-phase mean-centered Halton `(2,3)` jitter (`kTemporalJitterAmplitude = 1.0f`, max offset `±0.430 px < 0.5 px`), automatically matched by `temporalFrustumClip` and deferred/AO/SSGI projection offsets.
- Preserve **100% bit-identical** output when `temporalAntialiasing == Off` and keep all `161/161` existing image regression goldens untouched.

## Non-Goals

- Per-object motion vectors, TAAU temporal upscaling, post-TAA CAS sharpening pass, or new camera authoring/scene schema fields.
- Changing `TAA Off` behavior, history memory layout (`2 × RGBA16Float`), RenderGraph pass topology, or Android/PC memory budgets (`0 MiB` delta).
- PBR direct/IBL BRDF changes or Hi-Z temporal SSGI (tracked separately for P5.31+).

## Requirements

### Functional

- **R1 (Full-pixel Halton jitter & frustum enclosure).** In `src/renderer/include/atlantis/renderer/temporal_reprojection.h`, set `kTemporalJitterAmplitude = 1.0f`. All 8 mean-centered Halton `(2,3)` phases (`index = 1..8`) must remain strictly within `(-0.5, +0.5)` pixels (`max |x| = 0.4296875`, `max |y| = 0.3888889`) and enclosed by `temporalFrustumClip`.
- **R2 (Exposure-aware push constant layout).** In `src/renderer/include/atlantis/renderer/renderer.h`, replace `TemporalResolveConstants::padding[0]` with `float exposureScale = 1.0f;` (`std::array<std::uint32_t, 2> padding{}`), preserving `sizeof(TemporalResolveConstants) == 112` and shader push-constant byte size `112`. Populate `exposureScale = std::clamp(std::exp2(exposureCompensationEv), 1e-4f, 1e6f)` in `SceneRenderPipeline::temporalInput(...)` (defaulting to `1.0f` when omitted) and forward camera `exposureCompensationEv` from `SceneRenderPipeline` and `frame_capture.cpp`.
- **R3 (Perceptual variance TAA resolve).** In `shaders/temporal_antialiasing/taa_resolve.slang`:
  1. Dilate `currentDepth` over the 5-tap `+` cross *before* testing `if (depth >= 1.0) return float4(color, invalidDepth);`, keeping exact passthrough on open sky and deterministic cold frame 0 (`historyValid == 0`).
  2. Sample previous history `.a` depth with nearest texel lookup (unchanged depth/disocclusion rejection) and previous history `.rgb` with 5-tap Catmull-Rom bicubic (`c = 0.35`) clamped to `[max(min5, 0), min(max5, 65472)]` for anti-ringing.
  3. Transform current, 3×3 neighborhood, and history RGB to YCoCg and apply exposure-normalized Karis perceptual weighting `w = rcp(max(Y, 0.0) * exposureScale + 1.0)` before computing 3×3 moments `(m1, stdDev)`, temporal-contrast anti-flicker (`stDevMult = lerp(1.5 + lerp(0.0, 1.75, smoothstep(0.05, 0.7, temporalContrast)), 0.75, saturate(motion / 50.0))`), Playdead ray-to-AABB `directClipToAabb`, and blend.
  4. Modulate `baseBlend = 0.125` with HDRP `HistoryContrast` (`lerp(baseBlend, saturate(baseBlend / (1 + lumaContrast)), 0.35)`) and motion ramp (`lerp(blend, saturate(2 * blend), saturate(motion / 50.0))`, clamped `[0.03, 0.98]`), invert perceptual weighting `rcp(max(1.0 - resolved.x * exposureScale, 1e-4))`, convert back to clamped non-negative finite RGB `[0, 65472]`, and remove the legacy in-loop linear unsharp mask.
- **R4 (Off/determinism/coexistence preservation).** `TAA Off` remains bit-identical; `161/161` image regression goldens pass with zero refresh; cold captures preserve live temporal history deterministically; TAA + AO + SSGI + DoF + Blend + Planar Reflection coexist cleanly under Fatal VVL.

### Non-functional

- **R5 (Numerical safety, memory, and performance).** Zero `NaN`/`Inf`/negative HDR pixels across `exposureCompensationEv ∈ [-4, +10]`, `0 MiB` additional VRAM, `0` new manifest shaders (`150` unchanged), and resolve GPU cost within the existing `Spec 0170 R6` budget (`<= 1.25 ms` total TAA delta at 1080p).

## Proposed Design

Keep the existing RenderGraph pass, bindings (`currentColor`, `currentDepth`, `previousHistory`), `RGBA16Float` ping-pong history (scene-linear RGB + `log2(distance)` alpha), and 112-byte push constants. Only `temporal_reprojection.h`, `renderer.h`, `scene_render_pipeline.{h,cpp}`, `view_effects.cpp`, `frame_capture.cpp`, and `taa_resolve.slang` change. Storing scene-linear unexposed RGB in history while evaluating Karis compression as `c / (1 + Y * exposureScale)` and inverting via `c_p / (1 - Y_p * exposureScale)` is algebraically exact (`(c*E)/(1+Y*E)/E`), avoids re-exposing history on EV changes, and requires zero extra render targets.

## Architectural Impact

Partially supersedes [ADR 0213](../adr/0213-camera-depth-reprojected-temporal-history.md) Decisions 2 & 3 (jitter amplitude and resolve filter/perceptual space) via [ADR 0275](../adr/0275-perceptual-variance-taa-resolve-and-full-pixel-jitter.md). No RHI, Vulkan Backend, RenderGraph, Asset System, World, Authoring, Connection, Remote, SDK, or Editor changes.
