# ADR 0297 — GPU ROMA World Probe Single-Bounce Diffuse GI and Deferred Mutually-Exclusive Composition

- **Status:** Accepted
- **Date:** 2026-12-21
- **Spec:** [Spec 0260](../specs/0260-gpu-roma-and-world-probe-single-bounce-diffuse-gi.md)
- **Approval:** Accepted (slmao, 2026-12-21; joint Spec 0260 + Plan 0260 + ADR 0297 review)

## Context

[Spec 0256](../specs/0256-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md) ([ADR 0294](0294-core-vulkan-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md)) established core Vulkan 1.0 single-queue compute, `DeviceLocal` RW SSBOs, fragment RO SSBO slots (`10..13`), and RenderGraph buffer synchronization, while [Spec 0257](../specs/0257-cornell-box-analytical-gi-reference-and-roma-geometry-oracle.md) locked the CPU Cornell Box analytical GI ground truth and ROMA-2Z geometry oracle. Atlantis's current Deferred diffuse GI (`ssgi_trace` + `ssgi_compose`, [ADR 0292](0292-analytic-burley-diffuse-ibl-fgd-and-projective-world-disk-ssgi.md)) traces screen-space depth only and loses color bleed whenever colored emitters or walls leave the camera frustum.

Wave 2 introduces GPU ROMA occupancy rotation, analytical surface relighting, and a persistent World Probe irradiance/visibility grid on Windows Deferred while keeping `Legacy` rendering, Android builds, `kDeferredGiBudget` (26 MiB), and `Renderer`'s `Core + RHI + RenderGraph` boundary strictly intact.

## Decision

1. **D1 — Explicit `DiffuseGiMode` with strict mutual exclusion.**
   - Add `enum class DiffuseGiMode : std::uint8_t { Legacy, ProbeWorld }` (default `Legacy`; Wave 3 adds `ProbeHybrid`).
   - `Legacy` preserves existing Forward/Deferred/SSGI behavior with **0 B** allocated for ROMA/World Probe resources.
   - `ProbeWorld` is supported on Windows Deferred only and disables legacy `ssgi_trace` / `ssgi_diffuse_composition` completely (no dual allocation or execution). Unsupported paths (Forward, Android, missing compute capability, or `BudgetExceeded`) fall back cleanly to `Legacy` with a logged refusal reason.

2. **D2 — GPU ROMA-2Z rotation layout and bit-exact CPU parity.**
   - Store BOM (`N² × wordsPerColumn × uint32`) and 16-axis ROMA (`16 × N² × wordsPerColumn × uint32`, `N ∈ {64, 96, 128}`, `z` increasing with bit index; `4/3/2` contiguous `uint32` words per column) in `DeviceLocal` RW SSBOs.
   - `roma_rotate.comp.slang` (`[numthreads(8, 8, 1)]`, 1 thread per output 32-bit word) reconstructs each rotated column using ROMA-2Z dual sampling (`±0.25·dw` along `w`, out-of-bounds = empty, never clamped) from the exact same `RomaAxisGpu[16]` transform table as CPU `buildAxisPackedColumns()`, supporting full or masked dirty-axis refresh (`2/4/16` axes).

3. **D3 — Decoupled hit-surface relighting seam (Cornell analytical first, Bistro surface cache in Wave 4).**
   - Shared `roma_trace.slang` returns `{status (Hit/Escape/Outside/Invalid), tWorld, axis, sign, hitPos, hitNormal, radiance, confidence}`.
   - Wave 2 binds a read-only analytical Cornell surface SSBO (`17` oriented rects for exact local plane re-intersection + ceiling emitter-patch exclusion) and a `32×32` per-face packed `RGBA16F` direct exitant radiance SSBO (`0.133 MiB`, dynamically scaled by `lightIntensityScale` for zero-rebake dimming/toggle). `Escape` returns literal `0` in black environments; `Outside`/`Invalid` never fall back to sky.

4. **D4 — Double-buffered World Probe SSBO (`6×6` oct irradiance + `8×8` oct distance moments) and single-bounce update.**
   - Each probe slot occupies `576 B` (`36 × RGBA16F` irradiance + confidence, `64 × RG16F` normalized distance moments `(μ, m2)` clamped to `Dmax = 2 × spacing`, `32 B` metadata); two `DeviceLocal` ping-pong SSBOs (`1,331` slots = `1.462 MiB` for Cornell `11³`) are tracked explicitly by RenderGraph across frames.
   - `world_probe_update.comp.slang` (`[numthreads(64, 1, 1)]`, 1 workgroup per probe): threads `0..31` trace the 32 signed ROMA directions into shared memory (`β = 0` single-bounce), then threads `0..35` convolve normalized cosine-weighted irradiance $E(n) = \pi \sum a_i L_i / \max(\sum a_i, \varepsilon)$ in FP32 and threads `0..63` convolve distance moments with kernel $\max(\text{dot}(d, \omega), 0)^p$ (`p = 16` default, configurable), blending temporally via `exp(-dt / tau)` with instant reset on cold start or lighting-version change.

5. **D5 — Fragment RO SSBO Deferred composition and Renderer boundary preservation.**
   - `world_probe_compose.frag.slang` (reusing the fullscreen vertex shader; 2 variants: base and `+AO`) samples G-buffer textures (`bindings 1..7`) and reads `WorldProbeParams` + active `WorldProbeBuffer` via fragment RO SSBO `bindings 10..11`.
   - Performs 8-neighbor Chebyshev-weighted trilinear lookup (`Xb = X + normalBias·n + viewBias·V`, manual octahedral border-wrapping bilinear sampling, `gamma = 2.0`) and composes via `Dnew = ww·Response(Eworld) + (1 - ww)·Dbase`, `HDRout = HDRbase + fogTransmittance·(Dnew - Dbase)`.
   - `RenderPipelineShaderSet` gains `ComputeArtifactTable` (`id -> .comp.spv` path, populated by Runtime from `ShaderManifest::computeEntries`), keeping `Atlantis Renderer` strictly `Core + RHI + RenderGraph` only ([ADR 0237](0237-renderer-scene-pipeline-and-view-orchestration-boundary.md)).

6. **D6 — Strict 26 MiB GI budget and additive shader registry ceiling.**
   - All `ProbeWorld` allocations (full-res HDR composition target `15.820 MiB` + BOM `0.250 MiB` + ROMA `4.000 MiB` + World ping-pong `1.462 MiB` + tables `~0.15 MiB` ≈ `21.68 MiB` @ 1080p) are accounted against existing `kDeferredGiBudget = 26 MiB`; no budget ceiling is raised.
   - Shader manifest audit ceilings widen strictly by Wave 2's Windows-only entries: `uniqueCompute <= 3` (`+2`), `uniqueVertex+Fragment <= 209` (`+2` fragments), `uniqueVertex <= 54` and `android == 56` unchanged.

## Consequences

- **Positive:** View-independent off-screen color bleed works end-to-end on GPU inside the existing 26 MiB GI budget, with bit-exact CPU/GPU ROMA validation and clean separation from Wave 3 Screen Probe and Wave 4 Bistro Surface Cache.
- **Negative / Trade-offs:** Manual octahedral bilinear sampling in SSBO incurs ~8×4 texel reads per 1080p pixel in the full-res World-only reference pass; low-res or Screen-masked fast paths are deferred until Wave 3 benchmarks measure real GPU cost.
- **Zero regression:** `Legacy` path, Forward, Android, and all 163 image-regression goldens remain untouched.

## Alternatives Considered

- **Texture2DAtlas with hardware bilinear filtering for World Probes:** Rejected for Wave 2 — requires padded octahedral borders, storage-image writes (not in Spec 0256's minimal compute surface), and complicates ping-pong buffer sync; can be reconsidered only if Wave 3 profiling shows SSBO sampling is a bottleneck.
- **Sharing `DeferredGiResources` SSGI trace targets with `ProbeWorld`:** Rejected — blurs budget accounting and risks stale SSGI state leaking across mode switches; separate `ProbeWorldGiResources` with strict mutual exclusion keeps ownership and teardown clean.
