# Spec 0317 — Specular GI Productization: C ABI v1.24, C# SDK & Editor Selector (Wave 11B)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-26
- **Approval:** Approved (user, 2026-12-26; Q1/Q2 confirmed as recommended; renumbered `0316/0350 -> 0317/0351` on rebase onto `872fbec9` / PR #732)
- **Related Plan(s):** [Plan 0317](../plans/0317-specular-gi-capi-sdk-and-editor.md)
- **Related ADR(s):** [ADR 0351](../adr/0351-capi-v1-24-specular-gi-options-and-editor-selector.md) (extends [ADR 0323](../adr/0323-capi-v1-18-render-options-and-managed-host-selection.md), [ADR 0343](../adr/0343-hybrid-half-res-specular-gi-compute-trace-and-roma-fallback.md), [ADR 0347](../adr/0347-capi-v1-22-surfel-gi-editor-selection-and-dynamic-lighting-reactivity.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Wave 11B productizes Hybrid Real-Time Specular GI (`SpecularGiMode::Hybrid`, Spec 0309 / PR #722, mirror BOM-DDA fix PR #731) end-to-end across pure-C11 hosts, managed C# games (`Atlantis.Engine`), and `Atlantis.Editor`, mirroring Wave 10C (`Spec 0313` / `ADR 0347`):
1. **Binary-Compatible C ABI v1.24:** Bumps `ATLANTIS_CAPI_VERSION_MINOR` to `24u` (`1.24.0`), adds `AtlantisSpecularGiMode` (`Off = 0`, `Hybrid = 1`), and repurposes bytes `12..15` (`reserved` → `specular_gi_mode`) of the frozen `16 B` `AtlantisRenderOptions` struct (`0` stays `Off` for all v1.18–v1.23 callers).
2. **`Atlantis.Engine` C# SDK Parity:** Adds `SpecularGiMode` (`Off = 0u`, `Hybrid = 1u`) and `GameHostOptions.SpecularGiMode` (default `Off`), fail-fast `Deferred`-only validation in `GameHost.Run()`, and selective native ABI `>= 1.24` gating in `NativeRuntimeBridge.Create()`.
3. **`Atlantis.Editor` Launch & Interactive Specular GI Switcher:** Adds `--specular-gi off|hybrid` CLI/launch propagation and a **Specular GI** selector (`Off (IBL Only)`, `Hybrid (SSR + ROMA-2Z)`) in `Scene Rendering` via the existing `AskToLeave` + camera-preserving staged `ViewportWindow` owned-Runtime restart flow.

Adds **`0` new SPIR-Vs**, **`0 B` VRAM**, **`0` RHI/Vulkan/RenderGraph/Renderer/`atlantis.remote/1` changes**, and **`0` NuGet packages**.

## Motivation / Problem Statement

Wave 11A (PR #722) and PR #731 delivered production-quality Hybrid Specular GI on `atlantis_runtime` (`--render-path deferred --specular-gi hybrid`), supporting both standalone Deferred SSR (`Legacy + Hybrid`) and full indirect GI (`ProbeWorld`/`ProbeHybrid`/`ProbeSurfel + Hybrid`). Two productization gaps remain:
1. Pure-C11 and managed `Atlantis.Engine` games cannot opt into `SpecularGiMode::Hybrid` through `atlantis_rt_create_ex()` / `GameHostOptions`.
2. `Atlantis.Editor` propagates `--render-path` and `--diffuse-gi` but exposes no `--specular-gi` CLI flag or `Scene Rendering` selector (and its render-path tooltip still reads `SSR is not implemented`).

## Goals

- Enable C11 and managed `Atlantis.Engine` games to launch `Deferred` with `SpecularGiMode::Hybrid` (paired with `Legacy` or any `Probe*` Diffuse GI mode) via C ABI v1.24 without breaking v1.0–v1.23 binaries.
- Allow `Atlantis.Editor` users to launch with `--specular-gi off|hybrid` and toggle Specular GI interactively from `Scene Rendering` while preserving camera pose, active `DiffuseGiMode`, RenderDoc state, and unsaved-edit safety.

## Non-Goals

- Live in-process Specular GI switching over `atlantis.remote/1` without Runtime recreation.
- Adding new shaders, GPU buffers, Renderer/RHI/Vulkan/RenderGraph changes, Android Deferred/Specular GI execution, or NuGet packages.
- Modifying existing `165/165` image-regression goldens or `atlantis_runtime` CLI (`src/runtime/cli.cpp` already parses `--specular-gi off|hybrid`).

## Requirements

### Functional

- **R1 (Binary-Compatible C ABI v1.24 `AtlantisSpecularGiMode`).**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` from `23u` to `24u` (`1.24.0`) in `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`.
  - Keep `AtlantisRuntimeConfig`, `sizeof(AtlantisRenderOptions) == 16`, `atlantis_rt_create()`, and `atlantis_rt_create_ex()` binary-frozen.
  - Add `typedef enum AtlantisSpecularGiMode { ATLANTIS_SPECULAR_GI_OFF = 0, ATLANTIS_SPECULAR_GI_HYBRID = 1 } AtlantisSpecularGiMode;` and repurpose `AtlantisRenderOptions` bytes `12..15` from `uint32_t reserved` to `uint32_t specular_gi_mode` (`0 = Off`).
  - Map `specular_gi_mode` to `boot.specularGiMode` in `src/runtime/capi/src/runtime_capi.cpp`. Reject `specular_gi_mode > 1u` or `ATLANTIS_SPECULAR_GI_HYBRID` paired with `ATLANTIS_RENDER_PATH_DEFAULT`/`FORWARD` with `ATLANTIS_RESULT_INVALID_ARGUMENT`. Allow `ATLANTIS_SPECULAR_GI_HYBRID` with `ATLANTIS_DIFFUSE_GI_LEGACY` as well as all `Probe*` modes when `render_path == ATLANTIS_RENDER_PATH_DEFERRED`. Preserve Android C ABI header/symbol parity (Android runtime continues graceful Forward/`Off` degradation).

- **R2 (Managed `Atlantis.Engine` C# SDK Parity & ABI Guard).**
  - Add `public enum SpecularGiMode : uint { Off = 0u, Hybrid = 1u }` in `src/csharp/Atlantis.Engine/RenderDiagnostics.cs` and `public SpecularGiMode SpecularGiMode { get; set; } = SpecularGiMode.Off;` on `GameHostOptions` (`src/csharp/Atlantis.Engine/GameTypes.cs`).
  - Validate in `GameHost.Run()` (`src/csharp/Atlantis.Engine/GameHost.cs`): reject `(uint)options.SpecularGiMode > (uint)SpecularGiMode.Hybrid` or `options.SpecularGiMode != SpecularGiMode.Off` when `options.RenderPath != RenderPath.Deferred` (`ExitInitOrConfigError`).
  - Update `NativeRenderOptions` (`NativeTypes.cs`: `Reserved` → `SpecularGiMode`) and `NativeRuntimeBridge.Create()` (`NativeRuntimeBridge.cs`): route through `atlantis_rt_create_ex` whenever `SpecularGiMode != SpecularGiMode.Off`, requiring native ABI `>= 1.24` when `SpecularGiMode != SpecularGiMode.Off` (while keeping `>= 1.22` for `ProbeSurfel`, `>= 1.18` for other non-default render options, and `atlantis_rt_create` for all-default launches).

- **R3 (`Atlantis.Editor` CLI Propagation & Interactive Specular GI Selector).**
  - Add `--specular-gi off|hybrid` to `src/editor_app/Atlantis.Editor/Program.cs`: requires an Editor-owned Runtime; rejects `hybrid` paired with `--render-path forward` or omitted `--render-path` (fail-fast symmetry with `atlantis_runtime`, `GameHost`, and C ABI).
  - Propagate `SpecularGiMode` through `EditorOptions` (`MainWindow.cs`), `RuntimeLaunch` & `RuntimeProcess.BuildArguments()` (`RuntimeProcess.cs`: validates value & `deferred` requirement, forwards `--specular-gi <mode>`), `MainWindow.Viewport.cs`, `MainWindow.SavedScenes.cs`, `MainWindow.SceneSwitch.cs`, `SavedSceneWorkspace.cs`, and `SavedSceneWorkspaceReuse.cs`.
  - Extend `BuildSceneRenderingCard()` (`MainWindow.PostProcessing.cs`) with a **Specular GI** selector (`Off (IBL Only)`, `Hybrid (SSR + ROMA-2Z)`, `AutomationProperties.Name = "Scene Specular GI"`) using the same idle owned-Runtime enablement rule as **Diffuse GI**, and update the stale `Scene Render Path` tooltip to reflect Hybrid Specular GI (`SSR + ROMA-2Z`) + Planar Reflection.
  - Changing **Specular GI** runs `AskToLeave(...)` + camera-preserving staged `ViewportWindow` `RestartOwnedRuntimeAsync(...)` (`MainWindow.RenderDoc.cs`), automatically enabling `RenderPath = "deferred"` when `hybrid` is chosen and preserving `DiffuseGiMode`, `_camera`, `_renderDocEnabled`, and scene/catalog launch parameters. Switching **Diffuse GI** back to `legacy` preserves `SpecularGiMode`.

- **R4 (Verification & Regression Gates).**
  - C11 header test (`tests/runtime/capi/capi_header_c11_test.c`): `minor >= 24u`, `sizeof(AtlantisRenderOptions) == 16`, `offsetof(..., specular_gi_mode) == 12`, `ATLANTIS_SPECULAR_GI_OFF == 0`, `ATLANTIS_SPECULAR_GI_HYBRID == 1`.
  - C API validation & live Vulkan Fatal-VVL GPU test (`tests/runtime/capi/runtime_capi_tests.cpp`): invalid-combination checks (`Default`/`Forward` + `Hybrid`, `specular_gi_mode = 2u`) plus live `Deferred + Legacy + SpecularGi::Hybrid` and `Deferred + ProbeSurfel + SpecularGi::Hybrid` startup, frame step, PNG capture, and `0` VVL errors.
  - Project model, managed SDK & Editor tests: `tests/tools/project_model/project_model_tests.cpp` (`1.24.`), `tests/csharp/Atlantis.Engine.Tests/Program.cs` (`render-options`), `tests/csharp/check_csharp_rules.cmake`, `src/editor_app/tests/Atlantis.Editor.Tests/{DynamicCatalogTests.cs,PostProcessingPanelTests.cs,SavedSceneTests.cs}` (including live `--rendering-panel-0190-ui`), and `check_editor_app_packages.cmake`.
  - Full gates: Release suites (`runtime_capi`, `project_model`, `image_regression -L gpu` `165/165`, `csharp`, `editor_app`), Windows Debug Fatal-VVL (`runtime_capi`), and Android `arm64-v8a` build (`atlantis_runtime_host` + `atlantis_runtime_capi`).

### Non-functional

- **Zero Overhead When Off:** Default launches (`SpecularGiMode::Off`) stay bit-identical and continue calling `atlantis_rt_create()` in `Atlantis.Engine` (`0 B/frame`, `0 ms`).
- **Zero Regression:** v1.0–v1.23 C ABI binaries, `atlantis.remote/1` wire conformance, `165/165` image goldens, and Android builds remain green.

## Architectural Impact

Extends [ADR 0323](../adr/0323-capi-v1-18-render-options-and-managed-host-selection.md) (repurposing the 4-byte reserved slot of `AtlantisRenderOptions` at C ABI v1.24 while keeping binary layout frozen), [ADR 0343](../adr/0343-hybrid-half-res-specular-gi-compute-trace-and-roma-fallback.md) (surfacing `SpecularGiMode::Hybrid` to C11/C#/Editor), and [ADR 0347](../adr/0347-capi-v1-22-surfel-gi-editor-selection-and-dynamic-lighting-reactivity.md) (reusing owned-Runtime restart with zero `atlantis.remote/1` changes); recorded in [ADR 0351](../adr/0351-capi-v1-24-specular-gi-options-and-editor-selector.md). Introduces no new module dependencies, shaders, GPU buffers, or NuGet packages.

## Risks & Open Questions

- **Q1 (Repurpose `AtlantisRenderOptions.reserved` → `specular_gi_mode` at v1.24):** Reuse bytes `12..15` (`0 = ATLANTIS_SPECULAR_GI_OFF`) to keep `sizeof(AtlantisRenderOptions) == 16` and `atlantis_rt_create_ex()` binary-frozen for v1.18–v1.23 DLLs (future options beyond 16 B can extend via `struct_size` prefix check)? **(Recommended: yes)**
- **Q2 (Editor Specular GI Switch via Owned-Runtime Restart & Explicit CLI `--render-path deferred`):** Mirror `Spec 0313` by switching Specular GI via `AskToLeave` + camera-preserving owned-Runtime restart with zero `atlantis.remote/1` changes, requiring explicit `--render-path deferred` on CLI while the UI selector auto-enables `deferred` (and keeping `SpecularGiMode` intact when switching Diffuse GI to `legacy`)? **(Recommended: yes)**

## Out of Scope / Future Work

- Live mid-session Specular GI switching over `atlantis.remote/1`.
- Android Deferred/Specular GI compute execution or runtime quality-preset sliders.
