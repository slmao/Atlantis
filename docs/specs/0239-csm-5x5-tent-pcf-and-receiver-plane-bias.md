# Spec 0239 — Cascaded Directional Shadow 5×5 Tent PCF via `GatherRed` and Uniform-Flow Receiver-Plane Depth Bias

- **Status:** Approved
- **Approval:** Joint Spec + Plan + ADR approval; Design PR #648 merged as `b8a5afb1`
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0239](../plans/0239-csm-5x5-tent-pcf-and-receiver-plane-bias.md)
- **Related ADR(s):** [ADR 0280](../adr/0280-csm-5x5-tent-pcf-gather-and-receiver-plane-bias.md) (Accepted)

## Summary

Upgrade the opt-in 4-cascade directional shadow path (`camera._pad1.y > 1u`, [Spec 0230](0230-cascaded-directional-shadows-and-mask-casters.md) / [ADR 0271](../adr/0271-cascaded-directional-shadow-atlas-and-alpha-tested-casters.md)) in `shaders/common/directional_shadow.slang` and its 5 PBR receiver shaders from 4-tap `2×2` bilinear PCF with wide normal bias (`0.75 + 1.25·sinθ` texels) to:
1. Exact **5×5 Tent PCF** over the `6×6` texel footprint evaluated via **9 `GatherRed` (`3×3` `2×2`-gather) instructions**, strictly clamped inside each cascade's atlas tile.
2. **Uniform-control-flow geometric Receiver-Plane Depth Bias (RPB)** computed from `ddx(worldPosition)` / `ddy(worldPosition)` before light/cascade branching and projected through each cascade's orthographic view-projection matrix, clamped against silhouette spikes.
3. **Tightened cascade normal/depth bias** (`0.20 + 0.35·sinθ` texels) enabled without self-shadowing acne by per-texel RPB.

The legacy single-map directional shadow path (`camera._pad1.y <= 1u`, [ADR 0231](../adr/0231-authored-directional-shadow-coverage.md) / [ADR 0245](../adr/0245-directional-shadow-pcf.md)) and hard-shadow mode (`shadowPcf == 0.0`) remain bit-for-bit unchanged. Zero RHI, Vulkan Backend, RenderGraph, Renderer, Asset System, scene/artifact schema, VRAM, descriptor-binding, shader-manifest, or non-CSM golden changes.

## Motivation / Problem Statement

Post-Spec-0236 (`4315d5cd`, Bistro P5.31: 5-view equal-weight RGB8 MAE `8.8139`, Exterior `10.0017`, Interior `7.0322`), pass-by-pass attribution against Unity 6.3 HDRP isolates directional shadow-edge disagreement (`SHD_MISM`) on `9.7%–10.6%` of every exterior view (`MAE = 14.1–18.8`), with `8.0%–8.5%` concentrated within `≤3 px` of shadow boundaries:

- **Wide normal bias causes contact detachment (Peter-Panning):** `directional_shadow.slang:12` offsets receivers by `texelWorld * (0.75 + 1.25 * sinTheta)` (up to `2.0` texels vs Unity Bistro's `m_NormalBias = 0.1–0.4`), detaching contact shadows on narrow geometry (chair legs, Vespa wheel/fender, bollards, curbs). Tightening normal bias alone on `2×2` PCF improves `V02` by `−0.2908`, but pairing tight bias with a wider flat-depth `5×5` kernel introduces sloped-surface self-shadowing (`+0.0624` 5V regression without RPB).
- **2×2 bilinear PCF produces stair-stepped penumbras:** Unity HDRP Medium directional filtering (`directionalShadowFilteringQuality = 1`) uses a `5×5` Tent PCF kernel (`SampleShadow_GetTexelWeights_Tent_5x5`), smoothing sub-texel transitions across architectural and foliage edges.
- **Live 5-view Bistro verification (`P5.32`, `H1_gather_5x5_uniform_rpb`):** Replacing `2×2` CSM PCF with 9-tap `GatherRed` 5×5 Tent PCF + uniform-flow geometric RPB + tight bias drops Exterior MAE `10.0017 → 9.6841` (`−0.3176`) and 5-view MAE `8.8139 → 8.6233` (`−0.1906`, **3/3 CSM views improve**: `V01 −0.3339`, `V02 −0.2889`, `V03 −0.3301`; `V04/V05 0.0000`; `shift1 5.5749 → 5.4506`; `0` badHDR), outperforming both in-branch `ddx` 36-tap `SampleLevel` (`8.6315`) and 64-tap `7×7` Tent (`8.6276`) at `4×` fewer texture fetches.

## Goals

- Implement exact `5×5` Tent PCF via `3×3` `GatherRed` fetches (9 texture instructions) strictly clamped to each cascade tile when `camera._pad1.y > 1u && shadowPcf != 0.0`.
- Compute `dWorldDx = ddx(worldPosition)` and `dWorldDy = ddy(worldPosition)` at uniform control flow in every directional-shadow receiver shader (`resolve.slang`, `pbr_direct_lit*.slang`, `pbr_ibl*.slang`) and project them into cascade texel space for per-texel RPB (`tapDepth = receiverDepth + ox * rpb.x + oy * rpb.y`), clamped to `±(2.5 * texelWorld) / max(depthSpan, 0.001)` with non-finite fallback to `0.0`.
- Tighten CSM normal and receiver depth bias from `(0.75 + 1.25 * sinTheta)` / `(0.35 + 0.65 * sinTheta)` to `(0.20 + 0.35 * sinTheta)` / `(0.20 + 0.35 * sinTheta)`.
- Preserve legacy single-map directional shadows (`camera._pad1.y <= 1u`), `shadowPcf == 0.0` hard CSM mode, Forward/Deferred CSM parity, Fatal-VVL cleanliness, and `100%` of existing `tests/image_regression` goldens.

## Non-Goals

- Changing single-map (`shadowCascadeDistance == 0`) shadow filtering or bias, local point-light shadow filtering, cascade split fractions/atlas sizing, `rhi::Sampler` hardware comparison modes, or scene/artifact schemas.
- PCSS variable blocker search, `7×7` Tent PCF, contact shadows, Burley `DisneyDiffuse` IBL FGD, or multi-bounce temporal SSGI (tracked separately for P5.33+).

## Requirements

### Functional

- **R1 (Uniform-flow world derivatives).** Every receiver shader that calls `computeShadowFactor` (`shaders/deferred_opaque_probe/resolve.slang`, `shaders/pbr_direct_lit/pbr_direct_lit.slang`, `shaders/pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.slang`, `shaders/pbr_ibl/pbr_ibl.slang`, `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang`) must evaluate `dWorldDx = ddx(worldPosition)` and `dWorldDy = ddy(worldPosition)` before directional-light loops and `ndotl > 0.0` / cascade branches, and pass them to `computeShadowFactor(worldPosition, normal, ndotl, dWorldDx, dWorldDy)`.
- **R2 (Tightened CSM bias & clamped geometric RPB).** In `shaders/common/directional_shadow.slang`, `sampleDirectionalCascade` must apply:
  - `biasedPos = worldPosition + surfaceNormal * (texelWorld * (0.20 + 0.35 * sinTheta))`
  - `receiverDepth = ndc.z - (texelWorld * (0.20 + 0.35 * sinTheta)) / max(depthSpan, 0.001)`
  - Orthographic derivative projection `dNdcDx = mul((float3x3)vp, dWorldDx)`, `dNdcDy = mul((float3x3)vp, dWorldDy)`, `dTexDx = dNdcDx.xy * (0.5 * tileSize)`, `dTexDy = dNdcDy.xy * (0.5 * tileSize)`, solving the `2×2` linear system for `rpb = (dz/du, dz/dv)` when `abs(det) > 1e-6`, clamped component-wise to `±(2.5 * texelWorld) / max(depthSpan, 0.001)` and zeroed if non-finite.
- **R3 (Tile-clamped 5×5 Tent PCF via `3×3` `GatherRed`).** When `camera._pad1.y > 1u && shadowPcf != 0.0`, `sampleDirectionalCascade` must compute exact 1D `5×5` Tent weights `wx[6]`, `wy[6]` over `offset = texelCoord - floor(texelCoord) - 0.5` (`invArea = 0.16`) and evaluate the `6×6` texel footprint (`dx, dy ∈ [-2, 3]`) via `3×3` `shadowMapSampler.GatherRed` calls whose gather base `(tx0, ty0)` is clamped to `[0, tileSize - 2]`, mapping any tile-border texel `(x0/x1, y0/y1)` clamped to `[0, tileSize - 1]` to its exact gather component (`w=(0,0), z=(1,0), x=(0,1), y=(1,1)`), comparing each texel against `receiverDepth + ox * rpb.x + oy * rpb.y`, and returning `acc / max(wsum, 1e-5)`.
- **R4 (Invariance, parity, and zero golden churn).**
  - Single-map (`camera._pad1.y <= 1u`) and hard CSM (`shadowPcf == 0.0`) paths stay unchanged.
  - Forward and Deferred CSM receivers produce matching penumbra gradients, tight contact shadows, and zero sloped-surface self-shadowing acne.
  - All existing `tests/image_regression` goldens pass without refresh.

### Non-functional

- **R5 (Safety, portability, and performance).** Every compiled shader passes `spirv-val` cleanly; Vulkan 1.0 core `OpImageGather` (`GatherRed`) requires no extensions and compiles for both Windows and Android `arm64-v8a`; zero `NaN`/`Inf`/negative HDR pixels; Fatal-VVL GPU tests pass cleanly; official `--gate` performance check executed and reported honestly.

## Proposed Design

All shadow math stays consolidated in `shaders/common/directional_shadow.slang`, with 3-line uniform-flow `ddx`/`ddy` additions at the 5 existing `computeShadowFactor` call sites. No C++ renderer, RHI, sampler, descriptor-set, UBO layout, or asset-schema changes are needed (`OpImageGather` operates directly on the existing `Sampler2D shadowMapSampler` binding).

## Architectural Impact

Amends [ADR 0271](../adr/0271-cascaded-directional-shadow-atlas-and-alpha-tested-casters.md) Decision D4 (CSM filtering kernel and receiver bias) via [ADR 0280](../adr/0280-csm-5x5-tent-pcf-gather-and-receiver-plane-bias.md). Preserves [ADR 0231](../adr/0231-authored-directional-shadow-coverage.md) and [ADR 0245](../adr/0245-directional-shadow-pcf.md) for single-map shadows. No module boundary, RHI, Vulkan Backend, RenderGraph, Renderer, Asset System, World, Connection, Remote, SDK, or Editor changes.
