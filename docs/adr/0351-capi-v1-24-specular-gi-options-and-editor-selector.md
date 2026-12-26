# ADR 0351 — Binary-Compatible C ABI v1.24 `SpecularGiMode` Slot & Editor Owned-Runtime Specular GI Selector

- **Status:** Accepted
- **Date:** 2026-12-26
- **Spec:** [Spec 0317](../specs/0317-specular-gi-capi-sdk-and-editor.md)
- **Approval:** Accepted (user, 2026-12-26; joint sign-off; renumbered `0316/0350 -> 0317/0351` on rebase onto `872fbec9` / PR #732)
- **Extends:** [ADR 0323](0323-capi-v1-18-render-options-and-managed-host-selection.md), [ADR 0343](0343-hybrid-half-res-specular-gi-compute-trace-and-roma-fallback.md), [ADR 0347](0347-capi-v1-22-surfel-gi-editor-selection-and-dynamic-lighting-reactivity.md)

## Context

Wave 11A (`ADR 0343`) and PR #731 landed Hybrid Real-Time Specular GI (`SpecularGiMode::Hybrid`) on `atlantis_runtime`, while `ADR 0323` and `ADR 0347` established the frozen `16 B` `AtlantisRenderOptions` layout (`struct_size`, `render_path`, `diffuse_gi_mode`, `reserved = 0`) and `Atlantis.Editor`'s owned-Runtime restart pattern for startup-only render options. Surfacing `SpecularGiMode` to pure-C11 hosts, `Atlantis.Engine`, and `Atlantis.Editor` requires two bounded API decisions that preserve binary ABI stability and `atlantis.remote/1` discipline.

## Decision

1. **D1 — Repurpose `AtlantisRenderOptions` Bytes `12..15` (`reserved` → `specular_gi_mode`) at C ABI v1.24 with Selective Managed ABI Gating.**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `24u` (`1.24.0`), add `AtlantisSpecularGiMode` (`ATLANTIS_SPECULAR_GI_OFF = 0`, `ATLANTIS_SPECULAR_GI_HYBRID = 1`), and occupy bytes `12..15` of `AtlantisRenderOptions` as `uint32_t specular_gi_mode`.
   - `AtlantisRuntimeConfig`, `sizeof(AtlantisRenderOptions) == 16`, `atlantis_rt_create`, and `atlantis_rt_create_ex` remain 100% binary-frozen: pre-compiled v1.18–v1.23 callers that zero-initialized `reserved = 0` transparently select `ATLANTIS_SPECULAR_GI_OFF = 0`. Future options beyond 16 bytes can extend `AtlantisRenderOptions` via its leading `struct_size` prefix check without adding new create exports.
   - Enforce `ATLANTIS_SPECULAR_GI_HYBRID` only with `ATLANTIS_RENDER_PATH_DEFERRED`, explicitly permitting `ATLANTIS_DIFFUSE_GI_LEGACY` (standalone Deferred SSR) as well as `ProbeWorld`/`ProbeHybrid`/`ProbeSurfel`.
   - In `Atlantis.Engine`, require native ABI `>= 1.24` only when `SpecularGiMode != SpecularGiMode.Off`, preserving `>= 1.22` (`ProbeSurfel`), `>= 1.18` (other non-default options), and `atlantis_rt_create` (defaults) for full v1.11–v1.23 DLL compatibility.

2. **D2 — `Atlantis.Editor` Specular GI Selection via CLI Propagation & Owned-Runtime Restart (Zero `atlantis.remote/1` Changes).**
   - Forward `--specular-gi off|hybrid` alongside `--render-path` and `--diffuse-gi` across `Program.cs`, `RuntimeLaunch`, `RuntimeProcess`, and saved-scene helpers, requiring explicit `--render-path deferred` on CLI when `--specular-gi hybrid` is passed.
   - Add a **Specular GI** selector (`Off (IBL Only)`, `Hybrid (SSR + ROMA-2Z)`) in `MainWindow.PostProcessing.cs` (`Scene Rendering` card) that restarts an Editor-owned Runtime via the existing `AskToLeave` guard and camera-preserving staged `ViewportWindow` flow (`MainWindow.RenderDoc.cs`), auto-enabling `deferred` when `hybrid` is chosen while preserving `DiffuseGiMode`, `_camera`, and RenderDoc state (and keeping `SpecularGiMode` intact when Diffuse GI switches back to `legacy`).

## Consequences

- **Positive:** Completes Wave 11 Specular GI productization across C11, C# SDK, and `Atlantis.Editor` with zero new exports, zero new shaders/VRAM, zero `atlantis.remote/1` wire changes, and zero NuGet packages.
- **Trade-offs:** C/C++ callers that explicitly named `.reserved` on `AtlantisRenderOptions` (internal tests/runtime only) update to `.specular_gi_mode`; toggling Specular GI in `Atlantis.Editor` restarts the owned Runtime (`~1–2 s`, camera preserved) rather than hot-swapping pipelines mid-session, and external attached Runtimes remain read-only.
- **Zero regression:** Pre-compiled v1.0–v1.23 C ABI callers, `atlantis.remote/1` conformance, `165/165` image goldens, and Android builds remain unaffected.

## Alternatives Considered

- **Add `AtlantisRenderOptionsV2` / `atlantis_rt_create_ex2`:** Rejected — duplicates entry points and P/Invoke surface when `AtlantisRenderOptions` already has an explicit `reserved = 0` slot designed for additive extension.
- **Add a live `control.setSpecularGi` verb to `atlantis.remote/1`:** Rejected — violates `BootstrapConfig` startup-only ownership and expands wire codec, C# conformance vectors, CLI, and MCP when `Atlantis.Editor` already provides a camera-preserving, unsaved-edit-safe owned-Runtime restart flow.
