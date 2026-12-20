# ADR 0280: Cascaded Directional Shadow 5×5 Tent PCF via `GatherRed` and Uniform-Flow Geometric Receiver-Plane Depth Bias

- **Status:** Accepted
- **Acceptance:** Accepted in Design PR #648 (`b8a5afb1`)
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Related Spec:** [Spec 0239](../specs/0239-csm-5x5-tent-pcf-and-receiver-plane-bias.md)
- **Amends:** [ADR 0271](0271-cascaded-directional-shadow-atlas-and-alpha-tested-casters.md) Decision D4 (CSM filtering kernel and cascade receiver bias; single-map shadows in [ADR 0231](0231-authored-directional-shadow-coverage.md) and [ADR 0245](0245-directional-shadow-pcf.md), cascade split/atlas layout, `shadow_cast/mask`, and UBO layout remain unchanged)

## Context

[ADR 0271](0271-cascaded-directional-shadow-atlas-and-alpha-tested-casters.md) introduced the opt-in 4-cascade `2×2` directional shadow atlas using tile-clamped 4-tap `2×2` bilinear PCF and wide cascade normal/depth bias (`0.75 + 1.25·sinθ` / `0.35 + 0.65·sinθ` texels). Post-Spec-0236 (`4315d5cd`) attribution against Unity 6.3 HDRP shows that `8.0%–8.5%` of exterior Bistro pixels disagree within `≤3 px` of shadow boundaries (`MAE = 14.1–18.8`) due to two coupled limitations:
1. The `2×2` kernel creates stair-stepped edges compared to HDRP Medium's `5×5` Tent PCF (`directionalShadowFilteringQuality = 1`).
2. The `0.75–2.0` texel normal bias causes visible contact detachment (Peter-Panning), yet simply tightening bias on a wider flat-depth `5×5` kernel introduces sloped-surface self-shadowing (`+0.0624` 5V MAE regression in live ablation `E1`).

## Decision

1. **Exact `5×5` Tent PCF via `3×3` `GatherRed` (`9` texture instructions) inside each cascade tile (amends ADR 0271 D4):** When `camera._pad1.y > 1u && shadowPcf != 0.0`, replace the 4-tap `2×2` CSM filter in `shaders/common/directional_shadow.slang` with exact `5×5` Tent weights (`SampleShadow_GetTexelWeights_Tent_5x5`, `invArea = 0.16`) over the `6×6` texel footprint (`dx, dy ∈ [-2, 3]`). Fetch depth texels in `3×3` `2×2` blocks via Vulkan 1.0 core `shadowMapSampler.GatherRed` (`OpImageGather`) with gather base `(tx0, ty0)` clamped to `[0, tileSize - 2]` and exact border-texel component selection so no tap ever reads an adjacent cascade tile.
2. **Uniform-control-flow geometric Receiver-Plane Depth Bias (RPB) with tightened normal/depth bias (amends ADR 0271 D4):** Evaluate `dWorldDx = ddx(worldPosition)` and `dWorldDy = ddy(worldPosition)` before light/cascade branches in all 5 directional-shadow receiver shaders (`resolve.slang`, `pbr_direct_lit*.slang`, `pbr_ibl*.slang`), project them through the orthographic `shadowCascadeViewProjection[cascadeIndex]` `3×3` to solve `(dz/du, dz/dv)` in cascade texel space, clamp to `±(2.5 * texelWorld) / max(depthSpan, 0.001)` (with non-finite guard), and compare each of the 36 tent taps against `receiverDepth + ox * rpb.x + oy * rpb.y`. With RPB compensating slope across the `±2.5`-texel footprint, tighten cascade normal and depth bias to `0.20 + 0.35·sinθ` texels.
3. **Preserve legacy single-map and hard-shadow paths bit-identically:** Keep `camera._pad1.y <= 1u` (ADR 0231 / ADR 0245) and `shadowPcf == 0.0` untouched so all existing non-CSM image regression goldens stay unchanged.

## Consequences

### Positive

- Eliminates shadow stair-stepping and contact Peter-Panning without sloped-surface acne, improving all 3 exterior Bistro views in live verification (`V01 −0.3339`, `V02 −0.2889`, `V03 −0.3301`; `Ext 10.0017 → 9.6841`; `5V 8.8139 → 8.6233`, `−0.1906`, `shift1 −0.1243`, `0` badHDR).
- `3×3` `GatherRed` reduces texture instructions `4×` vs 36 `SampleLevel` taps while retaining exact per-texel RPB comparisons, requires zero RHI/sampler/descriptor/UBO/schema/VRAM changes, and works identically on Windows and Android Vulkan 1.0.
- Uniform-flow `ddx`/`ddy` avoids non-uniform quad-derivative artifacts at cascade and backface boundaries (`8.6233` vs `8.6315` for in-branch `ddx`).
- Zero existing `tests/image_regression` goldens require refresh.

### Negative / Trade-offs

- CSM PCF increases texture fetches per cascade-lit fragment from `4` `SampleLevel` taps to `9` `GatherRed` instructions (still bounded well below manual 36-tap or 64-tap filters; single-map and unlit/shadow-free fragments are unaffected).
- Deferred sky-to-geometry silhouette pixels rely on the `±2.5·texelWorld / depthSpan` RPB clamp to suppress 1-pixel `ddx`/`ddy` depth discontinuities.

## Alternatives Considered

- **Analytic shading-normal RPB (`-scale * (N·rx)/(N·rz)`):** Tested live (`G1`: `8.6622`, `−0.1517`); rejected because normal-mapped shading normals tilt `±20°` away from the rasterized shadow-map triangle plane on cobblestones and stone masonry, losing `0.085` MAE on `V02` and `0.093` on `V03` vs geometric `ddx`/`ddy`.
- **`7×7` Tent PCF (`64` texels / `16` gathers):** Tested live (`G3`: `8.6276`); rejected — nearly doubles texture fetches while scoring slightly worse than uniform-flow `5×5` Tent (`8.6233`) and regressing `V02` (`9.8301` vs `9.7951`).
- **Hardware `SamplerComparisonState` (`SampleCmpLevelZero`, 9 bilinear taps):** Rejected — requires new RHI/Vulkan Backend comparison-sampler plumbing and cannot apply exact per-texel RPB offsets inside each `2×2` hardware compare block.
- **36 manual `SampleLevel` taps with in-branch `ddx(ndc)`:** Tested live (`F1`: `8.6315`); superseded by `H1` (`8.6233`), which is both cleaner (uniform control flow) and `4×` fewer texture instructions.
