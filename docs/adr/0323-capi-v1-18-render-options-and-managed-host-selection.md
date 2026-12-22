# ADR 0323 — Additive C ABI v1.18 `atlantis_rt_create_ex` Render Options & Managed Host Selection

- **Status:** Accepted
- **Date:** 2026-12-23
- **Spec:** [Spec 0286](../specs/0286-capi-render-path-and-diffuse-gi.md)
- **Approval:** Accepted (user, 2026-12-23; joint Spec 0286 + Plan 0286 + ADR 0323 sign-off)
- **Extends:** [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0284](0284-configurable-present-mode-frame-gpu-timing-and-capi-v1-10-diagnostics.md), [ADR 0289](0289-deferred-full-res-temporal-gtao-and-ping-pong-history.md), [ADR 0321](0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md)

## Context

`atlantis_runtime_capi` freezes `AtlantisRuntimeConfig` via strict `config->struct_size == sizeof(AtlantisRuntimeConfig)` validation so compiled v1.0–v1.17 callers remain binary-compatible across minor releases. Meanwhile, `RuntimeApplication` already consumes `BootstrapConfig::renderPath` (`Forward` / `Deferred`) and `BootstrapConfig::diffuseGiMode` (`Legacy` / `ProbeWorld` / `ProbeHybrid`) at startup — resolving all Deferred, full-resolution temporal GTAO, perceptual TAA, and two-cascade ROMA-2Z Diffuse GI shaders directly from `shader_manifest.json`. Exposing these startup-time choices to pure-C11 hosts and `Atlantis.Engine` games requires an additive C ABI contract that neither breaks `AtlantisRuntimeConfig` nor silently ignores unsupported mode combinations.

## Decision

1. **D1 — Freeze `AtlantisRuntimeConfig`; add `atlantis_rt_create_ex` + 16-byte `AtlantisRenderOptions` (C ABI v1.18).**
   - `AtlantisRuntimeConfig` and `atlantis_rt_create()` remain byte-for-byte unchanged.
   - `atlantis_rt_create_ex(config, render_options, out_rt)` accepts an optional `const AtlantisRenderOptions*` (`{ struct_size, render_path, diffuse_gi_mode, reserved }`, `sizeof == 16`). Passing `NULL` is strictly equivalent to `atlantis_rt_create()`.
   - `render_options->reserved` must be `0`, reserving room for future additive flags without breaking v1.18 callers.

2. **D2 — Fail fast on incompatible GI/render-path combinations; preserve platform Forward fallback.**
   - Requesting `ATLANTIS_DIFFUSE_GI_PROBE_WORLD` or `ATLANTIS_DIFFUSE_GI_PROBE_HYBRID` with `ATLANTIS_RENDER_PATH_DEFAULT` or `ATLANTIS_RENDER_PATH_FORWARD` returns `ATLANTIS_RESULT_INVALID_ARGUMENT` in C and `ExitInitOrConfigError` in C# `GameHost` rather than silently downgrading GI.
   - On platforms built without `ATLANTIS_DEFERRED_FRAME` (such as Android), `atlantis_rt_create_ex` retains identical symbol/ABI availability and delegates to `RuntimeApplication`, which safely runs `Forward`.

3. **D3 — Keep default `GameHostOptions` backward-compatible with v1.11–v1.17 native DLLs.**
   - `GameHostOptions.RenderPath` defaults to `RenderPath.Default` and `GameHostOptions.DiffuseGiMode` defaults to `DiffuseGiMode.Legacy`.
   - `NativeRuntimeBridge.Create()` calls `atlantis_rt_create` when both options are at their defaults, and only requires native ABI `>= 1.18` + calls `atlantis_rt_create_ex` when a caller explicitly selects a non-default render path or diffuse GI mode.

## Consequences

- **Positive:** C# games immediately gain access to Atlantis's Deferred G-Buffer, full-res temporal GTAO, multi-bounce SSGI, and Wave 8 two-cascade ROMA-2Z real-time Diffuse GI with `0` shader/RHI/Renderer changes, `0 B/frame` managed overhead, and 100% binary backward compatibility for v1.0–v1.17 hosts.
- **Trade-offs:** Render path and Diffuse GI mode remain startup-only (matching `BootstrapConfig` and `atlantis_runtime`); changing them requires recreating the runtime instance.
- **Zero regression:** Existing `atlantis_rt_create` callers, Forward scenes, `163/163` image-regression goldens, and Android builds stay untouched.

## Alternatives Considered

- **Append fields to `AtlantisRuntimeConfig`:** Rejected — breaks `config->struct_size == sizeof(AtlantisRuntimeConfig)` for all pre-v1.18 callers and violates ADR 0284's frozen-config guarantee.
- **Add post-create setters (`atlantis_rt_set_render_path`):** Rejected — `RuntimeApplication::initializeSteps()` populates Deferred shader artifacts and initial diffuse-GI voxel caches during startup; post-create switching would duplicate initialization complexity for a startup-only choice.
- **Silently ignore `ProbeWorld`/`ProbeHybrid` when paired with `Forward`:** Rejected — hides configuration mistakes and makes visual debugging ambiguous.
