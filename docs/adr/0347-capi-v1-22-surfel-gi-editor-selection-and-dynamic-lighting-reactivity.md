# ADR 0347 — Additive C ABI v1.22 `ProbeSurfel`, Editor Owned-Runtime GI Restart & Two-Tier Dynamic Lighting Reactivity

- **Status:** Accepted
- **Date:** 2026-12-24
- **Spec:** [Spec 0313](../specs/0313-surfel-gi-capi-editor-and-dynamic-light-linkage.md)
- **Approval:** Accepted (user, 2026-12-25; joint sign-off, merged via PR #718; renumbered `0339 -> 0347` post-merge to deduplicate concurrent PR #717 `ADR 0339`, decision content unchanged)
- **Extends:** [ADR 0323](0323-capi-v1-18-render-options-and-managed-host-selection.md), [ADR 0326](0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md), [ADR 0334](0334-dynamic-local-lights-camera-ubo-tail-and-instanced-vegetation-wind.md), [ADR 0336](0336-surfel-tile-depth-mask-culling-and-uncontaminated-spatial-filter.md)

## Context

Wave 10B (`ADR 0336`) stabilized persistent world-space Surfel GI (`ProbeSurfel`), and `ADR 0334` added dynamic Point/Spot lights and `AtmosphereOverride` at C ABI v1.20. Making `ProbeSurfel` usable from managed games and `Atlantis.Editor` — and responsive to live dynamic lighting — requires three cross-module decisions that preserve binary ABI stability, `atlantis.remote/1` protocol discipline, and temporal GI stability.

## Decision

1. **D1 — Additive C ABI v1.22 Enumerator (`ATLANTIS_DIFFUSE_GI_PROBE_SURFEL = 3`) with Selective Managed ABI Gating.**
   - Append `ATLANTIS_DIFFUSE_GI_PROBE_SURFEL = 3` to `AtlantisDiffuseGiMode` and bump `ATLANTIS_CAPI_VERSION_MINOR` to `22u`, leaving `AtlantisRuntimeConfig`, `AtlantisRenderOptions` (`16 B`), `atlantis_rt_create`, and `atlantis_rt_create_ex` binary-frozen.
   - In `Atlantis.Engine`, gate `DiffuseGiMode.ProbeSurfel` on native ABI `>= 1.22` while keeping `>= 1.18` for `RenderPath`/`ProbeWorld`/`ProbeHybrid` and `atlantis_rt_create` for defaults, preserving full backward compatibility with v1.11–v1.21 native DLLs.

2. **D2 — `Atlantis.Editor` GI Mode Selection via CLI Propagation & Owned-Runtime Restart (Zero `atlantis.remote/1` Changes).**
   - Forward `--diffuse-gi` alongside `--render-path` in `Program.cs`, `RuntimeLaunch`, `RuntimeProcess`, and saved-scene helpers, requiring `--render-path deferred` explicitly when CLI users pass `--diffuse-gi probe-*`.
   - Expose an interactive **Diffuse GI** selector in `MainWindow.PostProcessing.cs` (`Scene Rendering` card) that switches GI modes for Editor-owned Runtimes via the existing `AskToLeave` unsaved-edit guard and camera-preserving staged `ViewportWindow` restart (`MainWindow.RenderDoc.cs` pattern), automatically enabling `deferred` for `Probe*` modes while leaving `atlantis.remote/1` unchanged.

3. **D3 — Two-Tier CPU Dynamic-Lighting Reactivity (`Step` vs. `Continuous`) into `ProbeWorldGiResources`.**
   - Track finalized frame lighting (`FrameLightingData`, active `LocalLightSpotData`, sky flag, environment generation) on CPU (`DiffuseGiLightingTracker`, `0` GPU readback) and pass `DiffuseGiLightingChange` (`None` / `Continuous` / `Step`) through `LiveViewPrepareInput`:
     - **`Step`** (discrete/large changes: count/sky/shadow-slot change, sun angle `> 5°`, intensity×luminance `> 25%`, spot cone `> 5°`, or position jump `> 0.5 m`): bump `lightingVersion`, run `4`-frame Surfel relight boost (`kSurfelWarmupUpdates`), and `2`-frame `staggeredStride = 1` Near/Far `WorldProbe` refresh so all GI modes converge within `T90 <= 6` frames while `surfel_spatial_filter`'s matching-version guard prevents stale bleed.
     - **`Continuous`** (smooth per-frame light motion): keep `lightingVersion` intact to prevent 1-sample Monte Carlo flicker, set `dynamicLightingActive` (`bit 3` in `SurfelParams.frameAndFlags.w`) for tighter surfel rotation (`ageSinceLit >= 3`) and higher EMA floor (`0.25`, relaxed 3σ clamp), and use responsive EMA (`0.55`) in `WorldProbe`/`ScreenProbe`.
     - **`None`**: bit-identical steady-state execution (`+0 ms`, `+0 B`).

## Consequences

- **Positive:** Completes end-to-end productization of `ProbeSurfel` across C11, C# SDK, and `Atlantis.Editor`, and links PR #711 dynamic Spot/Point lights and `AtmosphereOverride` into all three real-time Diffuse GI modes with zero new shaders, zero extra VRAM, zero protocol churn, and zero static-frame cost.
- **Trade-offs:** Changing Diffuse GI mode in `Atlantis.Editor` restarts the owned Runtime (typically `~1–2 s` with camera preserved) rather than hot-swapping pipelines mid-session; external attached Runtimes display GI mode read-only.
- **Zero regression:** v1.0–v1.21 C ABI hosts, `atlantis.remote/1` wire conformance, `165/165` image goldens, and Android builds stay clean.

## Alternatives Considered

- **Bump `lightingVersion` on every frame any light moves:** Rejected — resets `WorldProbe`/`ScreenProbe`/`ProbeSurfel` temporal history to 1 sample every frame during smooth flashlight/torch motion, causing visible Monte Carlo flicker and exhausting `maintPrioBudget`.
- **Add a live `control.setRenderOptions` verb to `atlantis.remote/1`:** Rejected — expands wire protocol, C++ remote codec, C# conformance vectors, CLI, and MCP for a startup-only `BootstrapConfig` choice when `Atlantis.Editor` already owns a camera-preserving, unsaved-edit-safe Runtime restart path.
