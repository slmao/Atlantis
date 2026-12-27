# ADR 0369: Specular GI LDS Pair-Packed Welford Variance and Two-Pass Ping-Pong A-Trous

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Human reviewer (approved 2026-12-27)
- **Linked Spec:** [Spec 0335](../specs/0335-specular-gi-svgf-denoiser-and-dynamic-emissive-linkage.md)

## Context

`SpecularGiResources` currently occupies `27.70 MiB` of its `30.00 MiB` `kDeferredSpecularGiBudget` at `1920×1080` (`2.30 MiB` remaining). Adding standard `float2(E[L], E[L²])` moment buffers (`2 × 4 MiB = 8 MiB`) plus a dedicated A-Trous ping-pong radiance buffer (`4 MiB`) would add `12 MiB` and breach the budget, while `half2(E[L], E[L²])` suffers fp16 catastrophic cancellation on HDR highlights (`L > 2.0`) and `VK_KHR_16bit_storage` violates Atlantis's pure Vulkan 1.0 `OpCapability Shader` rule.

## Decision

1. **D1 — Welford EMA Luminance Variance in 16-bit LDS Pair-Packed `uint` SSBOs (`1.978 MiB` total @ 1080p):**
   - Store direct EMA luminance variance `var_t = lerp(prevVar, (L_curr - L_prev)^2, alphaVar)` as a single `fp16` per half-res texel (reusing `L_prev = lum(prevRad)` already in `historyBuffers`), eliminating `E[L²] - E[L]²` cancellation across `[0..65504]`.
   - Pack two horizontally adjacent half-res texels `(evenX, oddX)` into one `uint` (`strideUints = (halfW + 1) / 2`) inside `varianceBuffers[0..1]` (`0.989 MiB` each). Because trace/filter workgroups are `8×8` (even width), threads write `f32tof16(var)` into `groupshared uint gVar[64]`, execute `GroupMemoryBarrierWithGroupSync()`, and only even `gtid.x` threads emit one race-free coalesced `uint` store — zero atomics, zero `StorageBuffer16BitAccess`.
2. **D2 — Zero-VRAM Two-Pass A-Trous Reusing Dead `prevSpecBuffer` / `prevVarianceBuffer`:**
   - Once `specular_gi_trace` finishes reading `prevSpecBuffer` and `prevVarianceBuffer` for frame `N`, neither buffer is read again (`currSpecBuffer` holds the uncontaminated temporal history for frame `N+1`).
   - Run `specular_gi_filter` twice with a `16 B` `SpecularFilterPush`:
     - Pass 0 (`stepSize=1`): `currSpec + currVar -> prevSpec + prevVar` (3×3 variance-guided filter + filtered variance).
     - Pass 1 (`stepSize=2`): `prevSpec + prevVar -> filteredSpec` (early-out passthrough for mirrors `< 0.14` and converged low-variance texels; stride-2 A-Trous for noisy glossy texels).
   - Preserves `currSpecBuffer` and `currVarianceBuffer` completely uncontaminated for frame `N+1`, adds **0 bytes** of radiance scratch VRAM and **0 new compute shaders**.
3. **D3 — Continuous Lighting & Emissive Revision Hold (`kSpecFlagDynamicLighting`):**
   - Represent continuous local-light motion and runtime emissive surface-cache updates with a 6-frame decaying `dynamicLightingFramesLeft` hold in `SpecularGiResources` (mirroring `ProbeWorldGiResources`), raising temporal `minAlpha` without clearing history.

## Consequences

- **Positive:** Fits cleanly at `29.68 MiB <= 30.00 MiB` (`0` budget bump), pure Vulkan 1.0 SPIR-V, `0` new shaders, zero temporal feedback contamination, and fast mirror/low-variance early-out keeps Bistro GPU cost minimal.
- **Negative / Trade-offs:** `RenderGraph` must enforce compute write-after-read barrier between `specular_gi_trace` (reading `prevSpec`/`prevVar`) and `specular_gi_filter_0` (writing `prevSpec`/`prevVar`), and `specular_gi_filter_0` -> `specular_gi_filter_1` (handled automatically by RenderGraph resource declarations). If a synthetic test supplies `prevSpecBuffer == nullptr`, the filter falls back to 1-pass `currSpec -> filteredSpec`.

## Alternatives Considered

- **Standard `RG16F` or `float2` moment buffers + dedicated ping-pong buffer (`+12 MiB`):** Rejected; exceeds `kDeferredSpecularGiBudget` (`30 MiB`) and introduces fp16 moment cancellation in `RG16F`.
- **`VK_KHR_16bit_storage` (`StructuredBuffer<half>`):** Rejected; violates Vulkan 1.0 `OpCapability Shader` purity.
- **Single-pass wider 5×5 filter:** Rejected; 25 taps per pixel doubles ALU/LDS pressure and still misses stride-2 reach needed for `roughness 0.30–0.55`.
