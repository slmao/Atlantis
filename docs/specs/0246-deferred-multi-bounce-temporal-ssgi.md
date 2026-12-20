# Spec 0246 — Deferred Multi-Bounce Temporal SSGI

- **Status:** Approved
- **Approval:** Joint Spec + Plan + ADR approval; Design PR #654 merged as `02812380`
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0246](../plans/0246-deferred-multi-bounce-temporal-ssgi.md)
- **Related ADR(s):** [ADR 0287](../adr/0287-deferred-multi-bounce-temporal-ssgi-and-ping-pong-history.md) (Accepted)

## Summary

Upgrade Atlantis's Deferred Screen-Space Diffuse GI (`shaders/screen_space_diffuse_gi/*` under `ATLANTIS_DEFERRED_SSGI` plus its `Renderer` / `SceneRenderPipeline` wiring) from static single-bounce 4-ray tracing ([ADR 0229](../adr/0229-deferred-ssgi-inputs-and-lifetime.md), [ADR 0255](../adr/0255-multiscale-gtao-multibounce-and-2d-physical-ssgi.md) D3) to **multi-bounce temporal SSGI** aligned with Unity 6.3 HDRP:
1. **Multi-bounce donor radiance:** Reproject screen-space ray hits into the previous frame's TAA HDR history (`taa_history_previous`, validating depth against its existing `log2(viewDistance)` alpha channel) with current-frame opaque HDR fallback on frame 0 / disocclusion and exposure-normalized HSV radiance clamping (`42.0 / exposureScale`).
2. **HDRP-aligned ray marching without backface black-kills:** Replace the `donorFacing <= 0.02 → (0,0,0)` black-kill and `abs(dzStep)` thickness bloat with HDRP camera-pullback ray origin bias, smooth towards-eye UV range clamping (`lerp(0.70, 0.12, smoothstep(0.0, 0.22, dir.z))`), forward-only depth-step coarse crossing, 4-step bisection enforcing exact `0.10 · hitSceneZ` relative thickness, and behind-surface miss termination.
3. **16-frame R2 temporal accumulation:** Ping-pong the half-resolution `RGBA16F` trace target (`trace[2]` on live views only; `kDeferredGiBudget` raised `22 → 26 MiB`; capture scratch stays single-frame with zero VRAM growth), rotating 4 cosine-weighted rays per frame across 16 phases (64 effective rays) and accumulating `E / π` in `.rgb` with sample count (`1..16`) in `.a` using exact half-texel-centered reprojection and depth disocclusion checks.
4. **Consistent multi-bounce AO coupling:** Store unbiased total indirect radiance (`hit + (1 - conf) · skySH / π`) in the Deferred trace buffer and apply `diffuseVisInBase` (`min(matVis, ao_mb)`) consistently to total indirect diffuse in `ssgi_compose.slang` (matching HDRP `Lit.hlsl:2064`).

Forward SSGI, GTAO, RHI interfaces, Vulkan Backend, Asset System, scene/artifact schemas, `kDeferredPeakBudget` (`144 MiB`), `kDeferredExtendedPeakBudget` (`152 MiB`), and all non-Deferred image-regression goldens remain untouched.

## Motivation / Problem Statement

Post-Spec-0239 (`db77304a`, Bistro P5.32: 5-view MAE `8.6233`, Ext `9.6841`, Int `7.0322`), pass-by-pass attribution against Unity 6.3 HDRP isolates SSGI as the largest remaining physically addressable gap (exact `M_LUT = 6.0` counterfactual ceiling `8.6233 → 8.0974`):

- **Backface black-kill crushes `V03`:** `ssgi_trace.slang` kills rays with `donorFacing <= 0.02` to pure black `(0,0,0)` at `0.85` coverage (`27.9%–38.6%` of `V03`'s stone facade/walls behind foreground railings), causing `V03` signed bias `−7.36` RGB (`+1.91` worse than disabling SSGI).
- **Single-bounce static 4-ray noise:** Without previous-frame radiance feedback or temporal accumulation, raw half-res trace Laplacian noise is `0.113–0.181` (`3.5×–10×` noisier than Unity's denoised `ssgi.raw`) and misses secondary interior bounce (`V04`, `V05`).
- **Split AO coupling:** Omitting `ao_mb` on `hitIrradiance` over-brightens crevices (`V01 +1.08`, `V02 +3.22`) while open surfaces sit `−1.19` to `−7.82` too dark.
- **Pre-Spec live 5-view feasibility (`P5.33`, 8 ablations `M1`–`M8`, `dEV = 0`):** Winning candidate `M8_final_cand` improves **5/5 Bistro views with zero regressions**: 5-view MAE `8.6233 → 8.1733 (−0.4500)` (`V01 8.1499`, `V02 9.7820`, `V03 9.5516 (−1.3949)`, `V04 6.3817 (−0.4853)`, `V05 7.0011 (−0.1963)`), cuts trace noise `5.0×–6.4×`, raises Unity `ssgi.raw` spatial correlation to `0.70–0.85`, produces `0` badHDR, and passes existing Fatal-VVL Deferred/SSGI GPU tests cleanly.

## Goals

- Add live-only ping-pong half-res `RGBA16F` SSGI history (`trace[2]`) and shared read-only RenderGraph import of `taa_history_previous` for Deferred SSGI without growing `kDeferredPeakBudget`, `kDeferredExtendedPeakBudget`, or cold-capture VRAM.
- Upgrade `deferred/ssgi_trace` and `deferred/ssgi_compose[_ao]` to multi-bounce donor lookup, 4-step bisection `0.10·z` ray marching, 16-frame R2 temporal accumulation, HSV radiance clamping, and consistent AO-on-total composition.
- Preserve deterministic cold captures (`historyValid = 0`, `colorHistoryValid = 0`, live history untouched), clean history invalidation on camera cuts / scene changes / resize / TAA resets, Forward SSGI bit-for-bit invariance, and Fatal-VVL cleanliness.

## Non-Goals

- Modifying Forward SSGI, GTAO (`ambient_occlusion.slang`), TAA resolve (`taa_resolve.slang`), scene/asset schemas, RHI APIs, or adding Hi-Z depth pyramids, motion-vector buffers, reflection probes, or second-pass spatial denoisers.
- Changing Bistro scene assets, exposure (`dEV = 0`), or Atlantis's `RGBA16F` precision.

## Requirements

### Functional

- **R1 (Deferred SSGI history & RenderGraph lifetime).**
  - `DeferredGiResources` owns `std::array<std::unique_ptr<rhi::HdrColorTarget>, 2> trace`, per-slot `initialized[2]`, ping-pong index `next`, `frameIndex`, `valid`, `previousClip`, `scene`, `cameraIdentity`, and a linear-clamp `rhi::Sampler` (`linearSampler`).
  - `prepareDeferredGi(..., bool isolated)` allocates both `trace[0]` and `trace[1]` for live views (`isolated == false`) within `kDeferredGiBudget = 26 MiB` (`26,312,704 B` measured at 1080p) and only `trace[0]` for isolated captures (`isolated == true`), preserving atomic all-or-nothing `"ssgi-budget"` refusal.
  - `Renderer::drawFrame` declares a single shared `taa_history_previous` RenderGraph resource read in `ShaderRead` by both `ssgi_trace` (binding 5) and `taa_resolve` when TAA history exists, plus `deferred_ssgi_history_previous` (binding 6) when prior SSGI history exists, transitioning the written `trace[curr]` to `ShaderRead` at frame end and falling back to `hdrColorTarget` when a history binding is absent.
  - `SceneRenderPipeline` invalidates GI history on scene generation change, camera identity change, resize, or TAA reset, and advances `next` / `frameIndex` / `previousClip` strictly in `commitLiveView`. Cold captures (`frame_capture.cpp`) run with `historyValid = 0`, `colorHistoryValid = 0`, `previousTrace = nullptr`, `previousColor = nullptr` and never mutate live GI history.
- **R2 (Push constants & descriptor bindings).**
  - `DeferredDiffuseGiConstants` (`static_assert(sizeof == 112)`) carries `projection`, `extent`, `projectionOffset`, `previousClipFromCurrentView`, `exposureScale`, `frameIndex`, `historyValid`, and `colorHistoryValid`.
  - `shaders/CMakeLists.txt` sets `SAMPLER_COUNT 6 FRAGMENT_PUSH_BYTES 112` for `deferred/ssgi_trace` and `FRAGMENT_PUSH_BYTES 112` for `deferred/ssgi_compose` and `deferred/ssgi_compose_ao`. Forward SSGI shaders retain their existing bindings and 48 B push constants.
- **R3 (Multi-bounce ray marching & donor validation).**
  - `traceScreenRayDeferred` starts from HDRP camera-pullback origin `center * (1 - min(0.004, 0.001 / max(N·V, 0.15))) + viewNormal * max(0.005, -center.z * 0.0005)`, scales screen UV reach smoothly by `lerp(0.70, 0.12, smoothstep(0.0, 0.22, dir.z))`, marches `kSteps = 32` quadratic steps up to `maxDist = 32.0`, uses forward-only `max(rayZ - prevRayZ, 0)` coarse crossing + 4-step bisection validated against exact `clamp(hitSceneZ * 0.10, 0.04, 1.0)`, aborts as sky miss on behind-surface emergence (`if (prevBehind) break`), and never applies donor-normal black-kills.
  - `fetchDonorRadiance` reprojects `donorPos` through `previousClipFromCurrentView`, validates `previousColorHistory.a` (`log2(z)`) within `0.14` of `log2(prev.w)` (ignoring `-65504.0` sky), falls back to current-frame `sceneColor` on frame 0 / disocclusion, and applies exposure-normalized HSV value clamping `maxVal = max(42.0 / max(exposureScale, 1e-4), 0.04)`.
- **R4 (Temporal accumulation & AO-consistent composition).**
  - `ssgi_trace.slang` rotates 4 cosine-weighted hemisphere rays across 16 frames (`frameIndex & 15u`) via R2 / golden-ratio offsets, forms unbiased total radiance `hit.rgb + (1 - hit.a) * (evaluateIrradianceSH(worldN) / pi)`, and blends with exact half-texel-centered reprojected `previousGiHistory` (`prevGiUv = clamp((prevUv * extent - 0.5) * 0.5 / halfExt, ...)`) gated by `|prevLogZ - expectedLogZ| < 0.08`, with `alpha = prevCount >= 8 ? 0.875 : prevCount / (prevCount + 1)` and `sampleCount = min(prevCount + 1, 16)`.
  - `ssgi_compose.slang` converts the `5×5` plane/normal-bilateral filtered radiance to `indirectIrradiance = (sum.rgb / total) * kPi` and applies `diffuseVisInBase` (`min(matVis, ao_mb)`) consistently to total indirect diffuse (`diffuseNew = albedoBrdf * diffuseVisInBase * indirectIrradiance`), preserving `materialClass == 1.0` direct-only scenes and sky passthrough (`skyMaxDiff == 0`).
- **R5 (Invariance, safety & performance).**
  - Forward SSGI (`ssgi_trace` / `ssgi_compose` without `ATLANTIS_DEFERRED_SSGI`) and all existing `tests/image_regression` goldens stay unchanged.
  - All Windows and Android `arm64-v8a` targets and shaders build cleanly (`spirv-val` clean), all Fatal-VVL GPU tests pass, zero `NaN`/`Inf`/negative HDR pixels occur, and official `--gate` performance verification is executed and reported.

## Proposed Design

Keep all changes localized to `shaders/screen_space_diffuse_gi/*`, `shaders/CMakeLists.txt`, `src/renderer/` (`deferred_frame.*`, `scene_render_pipeline.*`, `view_effects.cpp`, `renderer.cpp`), `src/runtime/src/frame_capture.cpp`, and `tests/runtime/runtime_smoke_gpu_tests.cpp`. Reusing `taa_history_previous`'s existing `log2(viewDistance)` alpha channel eliminates any need for a separate history depth texture or motion-vector pass.

## Architectural Impact

Amends [ADR 0229](../adr/0229-deferred-ssgi-inputs-and-lifetime.md) (Deferred SSGI inputs, descriptor counts, `kDeferredGiBudget` `22 → 26 MiB`, and ping-pong trace history lifetime) and [ADR 0255](../adr/0255-multiscale-gtao-multibounce-and-2d-physical-ssgi.md) Decision D3 (Deferred SSGI ray marching, multi-bounce donor lookup, temporal accumulation, and AO composition) via [ADR 0287](../adr/0287-deferred-multi-bounce-temporal-ssgi-and-ping-pong-history.md). Preserves module boundaries (`Renderer` owns pipeline/targets; `Runtime` owns frame capture; zero RHI, Vulkan Backend, Asset System, World, Connection, Remote, SDK, or Editor API changes).
