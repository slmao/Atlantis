# ADR 0289: Deferred Full-Resolution Temporal GTAO and Ping-Pong History Lifetime

- **Status:** Accepted
- **Acceptance:** Accepted in Design PR #657 (`6dfe89dc`)
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Related Spec:** [Spec 0248](../specs/0248-deferred-full-res-temporal-gtao.md)
- **Amends:** [ADR 0212](0212-sampleable-offscreen-color-graph-binding.md) (cross-frame `ShaderRead` sampleable `RenderTarget` history), [ADR 0225](0225-deferred-allocation-budget.md) (`kDeferredExtendedPeakBudget`), [ADR 0226](0226-deferred-ambient-occlusion-depth-and-composition.md) (Deferred AO resolution, ping-pong lifetime, budgets, and G-Buffer normal input), and [ADR 0265](0265-hdrp-gtao-formulation-and-authorable-ao-parameters.md) (Deferred GTAO evaluation & temporal resolve; Forward GTAO unchanged)

## Context

Under [ADR 0226](0226-deferred-ambient-occlusion-depth-and-composition.md) and [ADR 0265](0265-hdrp-gtao-formulation-and-authorable-ao-parameters.md), Deferred AO shares `ambient_occlusion.slang` with Forward AO: half-resolution (`960×540`) evaluation, 8 steps/side × 2 static slices, depth-derived geometric normals, unclamped `gtaoIntegrateArc`, and a `5×5` half-res bilateral upsample (`10×10` full-res footprint). Post-Spec-0246 Bistro attribution (`8.1733` 5-view MAE) shows Deferred GTAO is the largest remaining physically addressable gap (`−0.6233` exact counterfactual ceiling): geometric normals fail on curved/normal-mapped surfaces, unclamped grazing arcs (`→ 1.565`) wash out occluded slices, and half-res `5×5` upsampling smears contact crevices. Meanwhile, Deferred `OpaqueRecords` already outputs octahedral world normals in `opaque_shading` (`deferredRecords[1]`), and `Rgba8Unorm` `ao_visibility` only consumes `.r` downstream, leaving `.gba` free for un-powered temporal visibility and 16-bit log-depth history at zero extra depth-history buffer cost.

## Decision

1. **Cross-frame sampleable `RenderTarget` history reads in RenderGraph (amends ADR 0212):**
   - Extend `hasOnlySubsequentShaderReads()` in `src/render_graph/src/execution.cpp` to treat a sampleable `RenderTarget` bound with `incomingState == ResourceState::ShaderRead` as pre-produced by a previous frame, mirroring `HdrColorTarget` history reads in TAA ([ADR 0227](0227-deferred-camera-temporal-history.md)) and Deferred SSGI ([ADR 0287](0287-deferred-multi-bounce-temporal-ssgi-and-ping-pong-history.md)). Non-sampleable targets, non-`ShaderRead` reads, and same-pass read+write remain rejected.
2. **Full-res ping-pong `Rgba8Unorm` Deferred AO targets & budgets (amends ADR 0225, ADR 0226 D4):**
   - Live Deferred AO allocates three full-res `Rgba8Unorm` `RenderTarget`s: `ao_raw` (`halfTarget`), `ao_visibility_0` (`fullTarget`), and `ao_visibility_1` (`historyTarget`) — `26,738,688 B` (`25.50 MiB`) measured at 1080p. Isolated cold captures omit `historyTarget` (`~17.0 MiB`, `historyValid = 0`, 4-slice evaluate).
   - Raise Deferred AO budgets from `12 / 22 MiB` to **`27 MiB` (`Main`) / `38 MiB` (`Filtered`)**, and raise `kDeferredExtendedPeakBudget` from `152` to **`168 MiB`** (`kDeferredPeakBudget` remains `144 MiB`).
   - Invalidate live AO temporal history on scene reload, camera identity change, `radius`/`maxRadiusPixels` change, TAA reset, or AO disable; apply `intensity` in `ao_resolve` onto un-powered `.g` so intensity edits are immediate without temporal reset.
3. **Dedicated Windows-deferred full-res temporal GTAO shaders with G-Buffer shading normals (amends ADR 0226 D1, ADR 0265):**
   - Add `shaders/ambient_occlusion/deferred_ambient_occlusion.slang` registered as `deferred/ao_evaluate` and `deferred/ao_resolve` in `GROUPS windows_deferred runtime` (`+2` unique fragment SPIR-Vs, `197 → 199 <= 200`; `0` vertex SPIR-Vs; `android` unchanged at `49`), keeping Forward `ambient_occlusion.slang` bit-for-bit untouched.
   - `deferred/ao_evaluate` reads `opaque_shading` (`deferredRecords[1]`) oct world normals transformed by `(float3x3)camera.view` on `DeferredAoDepth::Main` (`useGbufferNormal = 1`, falling back to geometric depth normal on `DeferredAoDepth::Filtered`), marches 16 steps/side, clamps each slice via `saturate(gtaoIntegrateArc)`, and rotates 1 slice/frame across the HDRP 6-rotation × 4-offset schedule (4 slices/frame when `historyValid == 0`).
   - `deferred/ao_resolve` performs HDRP `4×4` depth-bilateral spatial filtering, reprojects bilinear `.g` history gated by nearest 16-bit log-depth `.ba` (`5%` relative threshold), applies `3×3` variance nudging (`lerp(2.625, 0.25, motionWeight)`) and adaptive feedback `lerp(0.85, 0.95, (1 − diff)²)`, and writes `(pow(finalVis, intensity), finalVis, packedDepth16.xy)` so `DeferredResolve` and `ssgi_compose_ao` require zero changes.

## Consequences

### Positive

- Pre-Spec live 5-view Bistro verification (`P5.34`, scale-matched `r = 2.52 / 2.74`) achieves **`0.955–0.985` Pearson correlation** against Unity HDRP `ao.raw` (`V04 MAE 0.0278, bias −0.0001, corr 0.9853`; `V05 MAE 0.0295, corr 0.9791`), cuts 5-view MAE **`8.1733 → 7.3117 (−0.8616)`** (`Int 6.6914 → 4.9340`, `V04 −1.22`, `V05 −2.30`, `V01 −0.81`, `V02 −0.30`), lowers `shift1` **`5.0930 → 4.3115`**, and produces `0` badHDR.
- Packing un-powered visibility (`.g`) and 16-bit log-depth (`.ba`) into `Rgba8Unorm` avoids allocating any extra depth-history buffer or `RGBA16F` AO targets (`25.5 MiB` vs `~50 MiB` in `RGBA16F`), leaves `DeferredResolve` / `ssgi_compose` / Forward AO / Android / existing goldens completely untouched, and stays within the existing `<= 200` SPIR-V registry ceiling.

### Negative / Trade-offs

- Live Deferred AO VRAM increases by `+14.5 MiB` at 1080p (`11.0 → 25.5 MiB`), raising `kDeferredExtendedPeakBudget` `152 → 168 MiB` (`+16 MiB`).
- Full-res 16-step evaluation (`1` slice/frame) trades higher per-pixel depth tap count for full-res crispness; verified via the official Windows performance gate during implementation.

## Alternatives Considered

- **Upgrade `ambient_occlusion.slang` in place for both Forward and Deferred:** Rejected — Forward lacks a G-Buffer shading normal attachment, Android mobile bandwidth budgets require half-res Forward AO, and changing Forward AO would break existing Forward image-regression goldens.
- **Use `HdrColorTarget` (`RGBA16F`) ping-pong targets to avoid touching RenderGraph Guard 2:** Rejected — doubles AO VRAM (`~50 MiB` at 1080p) and bandwidth for scalar visibility that fits cleanly in `Rgba8Unorm`, whereas the 3-line Guard 2 refinement matches `HdrColorTarget`'s existing cross-frame `ShaderRead` semantics.
- **Add a Hi-Z depth mip pyramid + compute pass:** Deferred — larger architectural scope (`+10 MiB` pyramid + compute RenderGraph passes); full-res 16-step fragment marching already achieves `0.955–0.985` correlation with Unity HDRP's Hi-Z GTAO.
