# ADR 0372: Unified GI Quality Tier Profiles, Prefix-Sized C ABI v1.28 Live Switching, and Zero-New-Shader Quarter-Res Specular GI

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Atlantis Owner
- **Acceptance:** Accepted (owner, 2026-12-27; joint Spec 0338 + ADR 0372 + Plan 0338 approval)
- **Related Spec:** [Spec 0338](../specs/0338-gi-quality-tiers.md)
- **Extends:** [ADR 0321](0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md), [ADR 0323](0323-capi-v1-18-render-options-and-managed-host-selection.md), [ADR 0326](0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md), [ADR 0343](0343-hybrid-half-res-specular-gi-compute-trace-and-roma-fallback.md), [ADR 0351](0351-capi-v1-24-specular-gi-options-and-editor-selector.md), [ADR 0369](0369-specular-gi-lds-pair-packed-variance-and-two-pass-atrous.md)

Record one decision and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

Waves 7–14B established Atlantis's real-time GI pipeline (`ProbeWorld`, `ProbeSurfel`, Near+Far ROMA-2Z cascades, and half-res 2-pass SVGF `SpecularGiMode::Hybrid`), wired into `AtlantisRenderOptions` (`28 B` at C ABI v1.26) and `Atlantis.Editor`. Shipping practical quality scalability (`Off / Low / Medium / High`) requires decisions across three constraints:
1. Shader manifest budgets (`uniqueVS = 64/64`, `totalGfx = 264/264`, `uniqueCS = 18/18`, Android `65/0`) are at their exact ceilings—adding tier-specific shader permutations is unacceptable.
2. Pre-compiled C ABI v1.18–v1.27 binaries and existing explicit `--diffuse-gi`/`--specular-gi` callers must keep identical binary layout and `High`-quality rendering behavior.
3. Games built on `Atlantis.Engine` need live mid-session GI quality switching (graphics settings menus) without tearing down the Vulkan device or window, whereas `Atlantis.Editor` communicates over `atlantis.remote/1` and must not bloat the wire protocol.

## Decision

1. **D1 — Pure `GiQualityProfile` Table Driving Dynamic GPU Allocation with `+0` New Shaders.**
   - `atlantis::renderer` owns `GiQualityTier` (`Off / Low / Medium / High`) and `constexpr giQualityProfile(GiQualityTier)`. All 4 tiers execute through the exact existing shader set (`+0 VS, +0 FS, +0 CS, +0 Android`):
     - `Off`: `Legacy` + `Specular::Off`, `0 B` GI VRAM.
     - `Low`: `ProbeWorld` Near 16 m only (`farCascadeEnabled = false`, no Surfel pool, `Specular::Off`), retaining full Near WorldProbe foliage/fog/water/transparent/VFX GI at minimal VRAM (`~10.3 MiB`) and GPU cost.
     - `Medium`: `ProbeSurfel` with half pool (`16,384` surfels, `131,072` tile entries, `2,048` steady / `4,096` warmup updates), Far Cascade enabled at staggered stride `12`, plus `SpecularGiMode::Hybrid` at **quarter-resolution (`divisor = 4`)**, `maxSsrSteps = 12`, `maxRoughness = 0.50`, and **1-pass** variance-guided SVGF filtering.
     - `High`: `ProbeSurfel` `32,768` surfels / `262,144` tile entries / `4,096` updates (`8,160` warmup), Far Cascade stride `8`, `SpecularGiMode::Hybrid` half-res (`divisor = 2`), `maxSsrSteps = 24`, `maxRoughness = 0.60`, 2-pass A-Trous—bit-identical to Wave 14A/14B.
   - `SpecularGiParams` (`kSpecFlagQuarterRes = 1u << 8u`), `SpecularComposePush` (`flagsAndDebug.x` bit `3`), and `SpecularFilterPush` (`flags` bit `0 = skipVarianceWrite` for safe 1-pass `passIndex = 0` dispatch against `dummyUintBuffer`) parameterize `2×` vs `4×` trace scale and 1-pass vs 2-pass filtering with zero push-constant or UBO layout expansion.
   - `ViewEffectsSettings::giQualityTier` defaults to `GiQualityTier::High` and is part of `DeferredKey`, so explicit mode callers stay bit-identical and live tier changes deterministically retire and reallocate GPU GI targets on the next frame.

2. **D2 — Prefix-Sized `AtlantisRenderOptions` (`32 B`) + Live `atlantis_rt_{set,get}_gi_quality_tier` at C ABI `v1.28`.**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `28u` (`1.28.0`), add `AtlantisGiQualityTier` (`DEFAULT = 0, OFF = 1, LOW = 2, MEDIUM = 3, HIGH = 4`), and append `uint32_t gi_quality_tier;` to `AtlantisRenderOptions` (`28 B -> 32 B`). `createRuntimeInternal()` accepts `16 B` (v1.24), `28 B` (v1.26), and `32 B` (v1.28) prefixes, treating omitted or `0` as `ATLANTIS_GI_QUALITY_DEFAULT`.
   - Non-default `gi_quality_tier` is mutually exclusive with non-default `diffuse_gi_mode`/`specular_gi_mode` across CLI, C ABI, `GameHostOptions`, and Editor CLI (`LOW..HIGH` require `Deferred`).
   - Add `atlantis_rt_set_gi_quality_tier` and `atlantis_rt_get_gi_quality_tier` backed by `RuntimeApplication::setGiQualityTier()` (and exposed on `IRenderDiagnostics` via default interface implementations gated on ABI `>= 1.28`). Switching to `Off` retires GPU GI buffers immediately (`0 B` GPU GI VRAM) while keeping CPU `diffuseGiVoxelCache_` warm for instant re-enable; cold `Deferred + Off -> Low/Medium/High` lazily extracts mesh pick geometry from the active catalog once on demand.

3. **D3 — `Atlantis.Editor` GI Quality Selector via CLI Forwarding & Owned-Runtime Restart (Zero `atlantis.remote/1` Changes).**
   - Consistent with [ADR 0351](0351-capi-v1-24-specular-gi-options-and-editor-selector.md) D2, `Atlantis.Editor` forwards `--gi-quality off|low|medium|high` and exposes a **GI Quality** selector in `Scene Rendering` that restarts an owned Runtime via `AskToLeave` + camera-preserving staged `ViewportWindow` reuse, clearing explicit Diffuse/Specular overrides (and vice versa) so conflicting flags are never emitted.

## Consequences

### Positive

- Delivers 4-tier real-time GI scalability (`Off < Low < Medium < High`) in GPU time and VRAM with `+0` shaders, `+0` Android manifest impact, `+0` `atlantis.remote/1` wire changes, and `+0` NuGet packages.
- Enables instant mid-session graphics-menu GI quality switching for pure-C11 and `Atlantis.Engine` C# games under clean Vulkan Validation Layers.
- Preserves 100% binary compatibility for v1.0–v1.27 C ABI callers and bit-identical behavior for existing `--diffuse-gi`/`--specular-gi` scripts and goldens.

### Negative / Trade-offs

- Keeping `surfelMetaBuffer` at its fixed `160 KiB` `kMetaUpdateQueueBase` offset leaves `~64 KiB` unused in `Medium` (`16,384` surfels) in exchange for zero changes to the 7 Surfel compute shaders.
- Retaining CPU `diffuseGiVoxelCache_` after a live `High -> Off` transition keeps CPU mesh/voxel cache resident until scene reload so re-enabling GI avoids disk I/O (GPU GI VRAM still drops to `0 B`).
- `Atlantis.Editor` GI Quality switches restart the owned Runtime (`~1–2 s`, camera preserved) rather than extending `atlantis.remote/1`.

## Alternatives Considered

- **Compile dedicated `MEDIUM` shader permutations (`*_med.comp.spv`):** Rejected — breaches the `18/18` compute and `264/264` graphics manifest budgets when existing uniforms and 2 unused flag bits already parameterize every knob cleanly.
- **Keep Specular GI at half-res in `Medium` and only drop SSR steps:** Rejected — leaves Specular GI VRAM pinned at `~29.8 MiB` and gives weak GPU separation between `Medium` and `High`; quarter-res + 1-pass filter cuts Specular GI VRAM by `~10.4 MiB` and compute threads by `4×`.
- **Add `control.setGiQuality` to `atlantis.remote/1` for Editor hot-swap:** Rejected — requires wire protocol revision, C# conformance vector updates, CLI & MCP updates, and duplicates Editor's already-proven owned-Runtime restart flow.
