# Spec 0366: Specular GI Mid-Roughness BOM-DDA, SSR↔ROMA Seam Smoothing & Chroma-Aware SVGF Convergence (Wave 20)

- **Status:** Approved
- **Author:** AI Agent (Wave 20 proposal)
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0366](../plans/0366-specular-gi-midrough-dda-and-seam-smoothing.md)
- **Approval:** Maintainer joint Spec+Plan sign-off (2027-01-01)
- **Related ADR(s):** None — see Architectural Impact (refines existing Specular GI compute shaders under [ADR 0343](../adr/0343-hybrid-half-res-specular-gi-compute-trace-and-roma-fallback.md) and [ADR 0369](../adr/0369-specular-gi-lds-pair-packed-variance-and-two-pass-atrous.md) with zero boundary, ABI, shader-count, descriptor, or VRAM changes)

## Summary

Upgrade Hybrid Specular GI (`specular_gi_trace.comp.slang` and `specular_gi_filter.comp.slang`, Deferred Medium/High) to eliminate 16-axis ROMA directional Voronoi faceting on mid-roughness glossy surfaces (`roughness in [0.26, 0.46)`), smooth screen-edge and camera-facing SSR↔ROMA handoff seams, and improve steady-state SVGF convergence with variance-adaptive firefly clamping and chroma-aware edge stopping—while preserving **`+0 B` VRAM**, **`+0` SPIR-V shaders** (`67/279/21` Desktop, `89/3` Android), **`+0` descriptors**, **`+0` C++/C/C# ABI changes**, and Bistro 1080p `run_gi_regression.py` `6/6 PASS`.

## Motivation / Problem Statement

Auditing `shaders/diffuse_gi/specular_gi_trace.comp.slang` and `shaders/diffuse_gi/specular_gi_filter.comp.slang` reveals three remaining reflection-quality limitations on glossy interiors and urban scenes (Cornell glossy floor/gold sphere, Bistro Interior bar/wood, Bistro Exterior wet stone):

1. **Mid-roughness 16-axis ROMA faceting (`specular_gi_trace.comp.slang:512, 577`):** Exact continuous BOM-DDA and cone-adaptive 4-tap coplanar prefiltering currently stop abruptly at `roughness < 0.26`. Glossy surfaces in `[0.26, 0.46)` snap reflection directions onto 32 discrete ROMA axes (`±25°` quantization) without coplanar prefiltering, creating directional faceting and noisy single-voxel lookups.
2. **Sharp SSR↔ROMA seams (`specular_gi_trace.comp.slang:135, 223, 305`):** `specEdgeFade()` transitions across only a `0.5%..4.5%` border, and camera-facing glossy rays (`viewDir.z > 0`) clip abruptly against `maxUv` without a smooth angular confidence fade, producing visible handoff lines and 1-frame history resets when reflections cross screen edges.
3. **Luminance-only SVGF bleeding & blind firefly clamping (`specular_gi_trace.comp.slang:737`, `specular_gi_filter.comp.slang:215`):** Steady-state firefly clamping uses a fixed `2.4×` ceiling ignoring Welford `prevVar`, while SVGF's photometric edge weight (`abs(nbLum - selfLum)`) ignores chroma differences, allowing opposite-hue reflections (e.g. red vs green walls) of similar luminance to bleed together.

## Goals

- Eliminate directional Voronoi faceting on mid-roughness glossy surfaces (`0.26 <= roughness < 0.46`) via bounded `40`-step BOM-DDA with automatic 16-axis ROMA continuation on `kTraceMaxSteps` and extended 4-tap coplanar tangent prefiltering.
- Smooth SSR↔ROMA handoff across both screen borders (`1%..9%`) and camera-facing glossy rays (`viewDir.z in [0.12, 0.55]`), eliminating visible seams and spurious history flushes on SSR↔ROMA transitions.
- Tighten steady-state GGX VNDF firefly convergence using Welford `prevVar` without slowing dynamic light/object response, and prevent cross-color reflection smearing in SVGF via chroma-aware edge stopping.
- Preserve `+0 B` VRAM, `+0` shaders, `+0` descriptors, `+0` ABI changes, `0` Fatal VVL errors, and Bistro 1080p `run_gi_regression.py --mode full` `6/6 PASS`.

## Non-Goals

- No new compute passes, descriptor bindings, G-Buffer channels, `SpecularGiParams` layout changes, or VRAM growth.
- No changes to mirror (`roughness < 0.08`) sharp-edge SSR/BOM-DDA paths, Forward Low (no Specular GI), or `specular_gi_compose.slang` bilateral upsample contract.
- No multi-bounce glossy-to-glossy ray recursion or hardware ray tracing.

## Requirements

### Functional

- **R1 — Adaptive-Step Mid-Roughness BOM-DDA & Coplanar Prefilter (`specular_gi_trace.comp.slang`):**
  - Extend bounded BOM-DDA from `roughness < 0.26` to `roughness < 0.46` with roughness-adaptive step caps:
    - `roughness < 0.26`: keep existing `96`-step cap and curved self-shell retry (`72` steps) verbatim.
    - `0.26 <= roughness < 0.46`: trace `traceBomDdaBounded(..., 40u)`; on `kTraceHit`, `kTraceEscape`, or `kTraceOutside`, mark `nearResolved = true`; on `kTraceMaxSteps`, leave `nearResolved = false` so existing 16-axis ROMA-2Z resolves distant voxels seamlessly.
  - Extend the 4-tap coplanar tangent prefilter (`stepV = clamp(round(hitT * roughness * 0.45 / max(cellH, 1e-3)), 1, 4)`) to all BOM-DDA hits with `0.12 <= roughness < 0.46`.
  - Rough surfaces (`roughness >= 0.46`, e.g. matte stone/foliage) continue bypassing BOM-DDA completely.

- **R2 — Smooth SSR↔ROMA Handoff & Seam-Tolerant Reprojection (`specular_gi_trace.comp.slang`):**
  - Widen `specEdgeFade(uv)` from `smoothstep(0.005, 0.045, ...)` to `smoothstep(0.01, 0.09, ...)` so screen-border SSR handoff blends gradually into BOM-DDA/ROMA.
  - Apply a smooth camera-facing confidence fade for glossy rays (`roughness >= 0.08`): `camFade = lerp(1.0, 1.0 - smoothstep(0.12, 0.55, viewDir.z), smoothstep(0.08, 0.18, roughness))`, multiplying `ssrConf` before `ssrConf < 0.99` fallback triggers so camera-facing glossy reflections blend into world-space cache smoothly before hitting `maxUv` cutoff.
  - In `fetchSpecHistorySample()`, keep strict `distRel < 0.45` for sharp mirrors (`roughness < 0.08`), and on `0.08 <= roughness < 0.14` allow smooth SSR↔ROMA source transitions (`cand.hitSource != currHitSrc`) up to `distRel < 0.70` (passing `currHitSrc` into `fetchSpecHistorySample`) to prevent 1-frame pops along moving SSR/ROMA boundaries.

- **R3 — Variance-Adaptive Firefly Clamping & Chroma-Aware SVGF Edge Stopping (`specular_gi_trace.comp.slang`, `specular_gi_filter.comp.slang`):**
  - In `specular_gi_trace.comp.slang`, for converged static glossy pixels (`roughness >= 0.14 && prev.age >= 6u && !dynLight && !surfDynamic`), compute `prevSigma = sqrt(max(prevVar, 0.0))` and tighten the soft-knee ceiling to `maxLum = min(prevLum * 2.4 + 0.30, prevLum + max(3.0 * prevSigma, 0.35 * prevLum + 0.12))`, preserving fast response on dynamic lights, moving bodies, and immature pixels (`age < 6`).
  - In `specular_gi_filter.comp.slang`, replace the luminance-only photometric distance `abs(nbLum - selfLum)` with chroma-aware `max(abs(nbLum - selfLum), 0.45 * length(nb.radiance - self.radiance))` inside `lW` so equal-luminance opposite-hue reflections do not bleed across material or wall reflection boundaries.

### Non-functional

- **Performance:** `tools/perf/run_gi_regression.py --mode full` passes (`6/6`) on RX 7900 XT 1080p; `bistro_gpu_span_p50 <= 9.234 ms` and steady-state `specular_gi_trace` P50 stays within `<= 106%` of baseline (rough `>= 0.46` surfaces untouched).
- **Memory & Ceilings:** `+0 B` VRAM (`Diffuse 19,519,232 B`, `Specular 31,327,488 B` High); `67/279/21` Desktop & `89/3` Android shaders; `4` Resolve Fragment SSBOs; `0` Fatal VVL errors; `0` NaN/Inf pixels.

## Proposed Design

All runtime edits stay inside existing Specular GI Slang shaders (`shaders/diffuse_gi/specular_gi_trace.comp.slang`, `shaders/diffuse_gi/specular_gi_filter.comp.slang`) with zero C++ pipeline, descriptor, or layout modifications:

1. **Trace (`specular_gi_trace.comp.slang`):**
   - Update `specEdgeFade` (`0.01..0.09`), add `camFade` inside `traceScreenSpaceSpecular`, pass `currHitSrc` to `fetchSpecHistorySample` for seam-tolerant `0.08..0.14` reprojection.
   - Extend bounded BOM-DDA to `roughness < 0.46` (`96` steps `< 0.26`, `40` steps `0.26..0.46` with ROMA fallback on `kTraceMaxSteps`) and coplanar 4-tap prefilter to `roughness < 0.46`.
   - Tighten steady-state firefly ceiling using `sqrt(max(prevVar, 0.0))` on static converged glossy pixels (`roughness >= 0.14, prev.age >= 6`).
2. **Filter (`specular_gi_filter.comp.slang`):**
   - Upgrade `lW` photometric distance to `max(abs(nbLum - selfLum), 0.45 * length(nb.radiance - self.radiance))`.

## Architectural Impact

**None.** No module boundary, public C++/C/C# API, descriptor layout, RenderGraph pass topology, VRAM allocation, shader count, or GPU struct layout changes.

## Alternatives Considered

- **Full-range BOM-DDA up to `roughness = 0.60` with `96` steps:** Rejected — wastes compute on wide-lobe rough Bistro stone/foliage where 16-axis ROMA + SVGF is already smooth and fast.
- **Separate temporal reprojection pass or additional history buffer for SSR vs World:** Rejected — adds VRAM and new compute passes, violating Phase 1 ceilings (`max_cs_permutations = 21`).

## Testing & Verification Plan

1. **CPU Unit Tests (`tests/renderer/diffuse_gi_tests.cpp`):** Verify Wave 20 helper contracts: adaptive BOM-DDA step schedule (`< 0.26 -> 96`, `[0.26, 0.46) -> 40`, `>= 0.46 -> 0`), `specEdgeFade` & `camFade` monotonicity/bounds, variance-adaptive firefly ceiling bounds vs `prevVar`, and chroma-aware SVGF edge-stopping separation on equal-luminance opposite-hue pairs.
2. **Fatal-VVL GPU Tests (`tests/vulkan_backend/specular_gi_gpu_tests.cpp`):**
   - Mid-roughness (`roughness = 0.34`) off-screen glossy reflection verifying smooth BOM-DDA spatial consistency (zero NaN/Inf, tight variance across a planar glossy reflector reflecting a sharp colored boundary) and zero regression across existing mirror/rough/dynamic/Far-Field assertions.
   - Equal-luminance red/green split reflection check verifying chroma-aware SVGF edge preservation (red half stays strongly red-dominant, green half stays strongly green-dominant without cross-bleed).
   - Fatal VVL `0` errors across `[specular_gi],[surfel],[gi_baseline],[diffuse_gi]`.
3. **Hardware Benchmark & Visual Check (RX 7900 XT):**
   - `atlantis_shader_system_tests` (`67/279/21`, `89/3`), `atlantis_renderer_tests`, `tools/perf/run_gi_regression.py --mode full` (`6/6 PASS`).
   - Visual captures on Cornell Box (brushed gold sphere `roughness ~ 0.30` + glossy floor strip) and Bistro Interior (varnished wood bar + bottles) confirming smoother mid-roughness reflections, clean SSR↔ROMA transitions, and preserved mirror sharpness.

## Risks & Open Questions

- **Risk — Extra BOM-DDA cost on Bistro scenes with many `0.26..0.46` surfaces:** Mitigated by capping `0.26..0.46` at `40` steps (early-exiting on first hit) and verifying Bistro 1080p `run_gi_regression.py --mode full` (`<= 9.234 ms`) and `specular_gi_trace` P50; fallback if trace P50 exceeds `106%` is narrowing the mid-roughness BOM-DDA cap to `roughness < 0.40` or `32` steps.
- **Risk — Chroma edge-stopping over-tightening SVGF on noisy rough pixels:** Mitigated by the conservative `0.45` chroma scale multiplied by the existing variance-scaled `invLumScale` (`phiL` already relaxes `2.2 -> 4.6` with roughness).

## Out of Scope / Future Work

- Updating `D:\atlantis_roma_gi_showcase.html` with Wave 19 + Wave 20 visuals (optional standalone showcase refresh after Wave 20 merges).
- Multi-bounce glossy-to-glossy specular chains or hardware ray tracing (future phase).
