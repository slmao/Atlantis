# ADR 0343 — Post-Resolve Hybrid Half-Res Compute Specular GI with ROMA-2Z Dual-Cascade Fallback

- **Status:** Accepted
- **Date:** 2026-12-25
- **Spec:** [Spec 0309](../specs/0309-hybrid-specular-gi.md)
- **Approval:** Accepted (user, 2026-12-25; joint Spec 0309 + Plan 0309 + ADR 0343 sign-off; renumbered `0306/0340 -> 0309/0343` on rebase onto `origin/main` `261cae15` after PRs #719–#721)
- **Extends:** [ADR 0294](0294-compute-shader-stage-and-rendergraph-dispatch.md), [ADR 0302](0302-compact-surface-cache-and-derivative-free-relighting.md), [ADR 0321](0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md), [ADR 0336](0336-surfel-tile-depth-mask-culling-and-uncontaminated-spatial-filter.md)

## Context

`DeferredResolve` (`resolve.slang`) already occupies all `4/4` fragment read-only storage buffers (`b10..b13`, `kMaxFragmentStorageBuffers = 4`) and up to `8/8` sampled textures (`b1..b8`), while Atlantis's RHI compute stage exposes `UniformBuffer`, `SampledTexture`, and `StorageBuffer` (`kMaxComputeBindings = 16`) with no `StorageImage` or runtime mip-chain generation. Adding real-time Specular GI (SSR + off-screen world fallback) must respect these RHI invariants, support Frame-0 / TAA-off screen-space color hits, conserve energy against `specIbl`, and impose zero overhead when disabled.

## Decision

1. **D1 — Schedule Hybrid Specular GI as a Post-`DeferredResolve` 3-Pass Stage (`specular_gi_trace` → `specular_gi_filter` → `specular_gi_compose`).**
   - Running after `DeferredResolve` leaves `resolve.slang` 100% untouched (zero VGPR/SSBO pressure and zero regression when `SpecularGiMode::Off`), provides current-frame `hdrColorTarget` (direct + real-time Diffuse GI + emissive) for Frame-0 / TAA-off / disoccluded SSR hits alongside `sharedTemporalPrevious` for multi-bounce reflections, and works across every Deferred mode (`Legacy`, `ProbeWorld`, `ProbeHybrid`, `ProbeSurfel`).
   - Half-resolution ping-pong history (`specHistory[0..1]`) and filtered output (`specFiltered`) use `DeviceLocal` `uint2` SSBOs (`3.96 MiB` each @ 1080p: `RGB9E5` radiance + `{f16(hitDist), u8(conf), u8(age)}`) so no `StorageImage` RHI extension is needed. `specular_gi_compose` binds `8` sampled textures + `1/4` Fragment RO SSBO (`b10`) and writes energy-conserving IBL delta into `specComposition` (`15.82 MiB`, `27.90 MiB` total under `kDeferredSpecularGiBudget = 30 MiB`).

2. **D2 — Unified Compute Ray Tracer: GGX VNDF Screen-Space March + ROMA-2Z O(4-Word) Near `128³` / Far `64³` Continuation + Virtual-Hit Parallax Reprojection.**
   - A single pure Vulkan 1.0 compute shader (`diffuse_gi/specular_gi_trace`, `16/16` bindings) traces roughness-adaptive SSR (`20/14/10` steps + `3/2`-step bisection) for `roughness < 0.45` (smoothly blending out over `0.45..0.60`), seamlessly continuing misses or high-roughness rays through the already-lit Near `128³` O(4-word) ROMA-2Z bit-scan (`traceRomaAxis` + `surfaceLitRadiance`) and Far `64³` `WorldProbe` continuation (leaving sky escape at `confidence = 0` so `specular_gi_compose` preserves prefiltered sky IBL).
   - Temporal reprojection blends virtual reflected hit position (`P_surf + rayDir * hitDist`) at low roughness with surface position at higher roughness, preventing mirror ghosting under camera motion while `specular_gi_filter` (`12×12` LDS-cached `3×3` À-Trous contact-hardening bilateral filter) writes to a separate `specFiltered` buffer so raw temporal history stays uncontaminated (matching ADR 0336 D2).

3. **D3 — Stage Engine + CLI (`Wave 11A`) Ahead of C ABI / Editor Exposure (`Wave 11B`).**
   - Validate rendering quality, Bistro 1080p GPU timing (`<= 1.35 ms`), and P5.34 `bistro-unity` visuals behind `--specular-gi off|hybrid` before freezing public C ABI / C# SDK / Editor controls in a dedicated follow-up.

## Consequences

- **Positive:** Completes real-time Diffuse + Specular GI on Atlantis with zero RHI/Vulkan/RenderGraph/`resolve.slang`/Android changes, pure Vulkan 1.0 SPIR-V, exact energy conservation, off-screen/behind-camera local reflections, and closed-room sky-leak elimination.
- **Trade-offs:** Adds `27.90 MiB` VRAM @ 1080p when `SpecularGiMode::Hybrid` is enabled (`0 B` when Off) and `+2` compute / `+1` fragment Windows-only SPIR-Vs.
- **Zero regression:** When `SpecularGiMode::Off`, `Legacy`, `ProbeWorld`, `ProbeHybrid`, `ProbeSurfel`, `165/165` image goldens, and Android builds are untouched.

## Alternatives Considered

- **Merge Specular GI evaluation into `DeferredResolve` (`resolve.slang`):** Rejected — `DeferredResolve` already saturates `4/4` Fragment SSBOs and `8/8` textures, has no current-frame `hdrColorTarget` yet for Frame-0 / TAA-off SSR, and risks VGPR slowdown on Diffuse-only modes.
- **Add RHI `StorageImage` + multi-mip Hi-Z depth pyramid:** Rejected for Wave 11A — widens RHI/Vulkan Backend/RenderGraph scope when adaptive SSR + `uint2` SSBOs + O(4-word) ROMA-2Z fallback already achieve `+0.811 ms` net (`0.672 ms` standalone) @ 1080p with zero RHI churn.
